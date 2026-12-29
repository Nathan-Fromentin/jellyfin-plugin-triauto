using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TriAuto.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Jellyfin.Plugin.TriAuto.Services;

/// <summary>Analyse les dossiers surveillés et range les fichiers terminés.</summary>
public sealed class SorterService
{
    private const string TempSuffix = ".triauto-tmp";

    // Dossier de travail créé à côté d'une archive : "Nom.triauto".
    private const string WorkSuffix = ".triauto";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".flv", ".ogm"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt", ".sup"
    };

    // Fichiers témoins laissés à côté d'un téléchargement en cours.
    private static readonly string[] PartialSuffixes = { ".part", ".aria2", ".crdownload", ".!qB", ".!ut", ".tmp" };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SorterService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, Observation> _seen = new();
    private readonly HashSet<string> _reported = new();
    private readonly Dictionary<string, Observation> _seenArchives = new();
    private readonly HashSet<string> _failedArchives = new();
    private HashSet<string>? _processed;

    public SorterService(ILibraryManager libraryManager, ILogger<SorterService> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <param name="manual">Lancement manuel : un fichier assez ancien est accepté dès le premier passage.</param>
    public async Task<int> RunAsync(bool manual, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return 0;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = plugin.Configuration;
            if (manual)
            {
                // Un lancement manuel réaffiche tous les messages dans les logs.
                _reported.Clear();
                _failedArchives.Clear();
            }

            if (config.ExtractArchives)
            {
                await Task.Run(() => ExtractArchives(config, manual, cancellationToken), cancellationToken).ConfigureAwait(false);
            }

            var files = FindCandidates(config, manual);
            var done = 0;
            for (var i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (Process(files[i].Root, files[i].File, config))
                    {
                        done++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ReportOnce(files[i].File.FullName, ex.Message);
                }

                progress?.Report(100d * (i + 1) / files.Count);
            }

            if (done > 0 && config.ScanLibraryAfterSort && !config.DryRun)
            {
                _libraryManager.QueueLibraryScan();
            }

            return done;
        }
        finally
        {
            _lock.Release();
        }
    }

    private List<(string Root, FileInfo File)> FindCandidates(PluginConfiguration config, bool manual)
    {
        var ready = new List<(string Root, FileInfo File)>();
        var current = new HashSet<string>();
        var stability = Stability(config);
        var now = DateTime.UtcNow;

        foreach (var (root, files) in WatchedFiles(config))
        {
            foreach (var file in files)
            {
                if (!VideoExtensions.Contains(file.Extension) || HasPartialMarker(file))
                {
                    continue;
                }

                long size;
                DateTime modified;
                try
                {
                    size = file.Length;
                    modified = file.LastWriteTimeUtc;
                }
                catch (IOException)
                {
                    continue;
                }

                if (size == 0 || size < MinimumSize(config) || IsSample(file.Name, file.Directory?.Name, size))
                {
                    continue;
                }

                current.Add(file.FullName);
                var stable = IsStable(_seen, file.FullName, size, modified, now, stability, manual);

                // Une vidéo extraite n'apparaît sous son vrai nom qu'une fois complète.
                if (stable || WorkFolder(file, root) is not null)
                {
                    ready.Add((root, file));
                }
            }
        }

        foreach (var gone in _seen.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _seen.Remove(gone);
            _reported.RemoveWhere(r => r.StartsWith(gone + "|", StringComparison.Ordinal));
        }

        return ready;
    }

    private IEnumerable<(string Root, IEnumerable<FileInfo> Files)> WatchedFiles(PluginConfiguration config)
    {
        var destinations = new[] { config.MoviesPath, config.SeriesPath, config.AnimePath, config.AnimeMoviesPath, config.UnknownPath }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(FullPath)
            .ToList();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        foreach (var root in Lines(config.DownloadPaths).Select(FullPath).Distinct())
        {
            if (!Directory.Exists(root))
            {
                ReportOnce(root, "dossier surveillé introuvable");
                continue;
            }

            if (destinations.Any(d => IsInside(root, d)))
            {
                ReportOnce(root, "le dossier surveillé est dans un dossier de destination, il est ignoré");
                continue;
            }

            yield return (root, new DirectoryInfo(root).EnumerateFiles("*", options)
                .Where(f => !destinations.Any(d => IsInside(f.FullName, d))));
        }
    }

    private void ExtractArchives(PluginConfiguration config, bool manual, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var current = new HashSet<string>();
        foreach (var (root, files) in WatchedFiles(config))
        {
            var sets = ArchiveSet.Group(files.Where(f => WorkFolder(f, root) is null));
            foreach (var set in sets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long size;
                DateTime modified;
                try
                {
                    size = set.Volumes.Sum(v => v.Length);
                    modified = set.Volumes.Max(v => v.LastWriteTimeUtc);
                }
                catch (IOException)
                {
                    continue;
                }

                current.Add(set.First);
                var stable = IsStable(_seenArchives, set.First, size, modified, now, Stability(config), manual);
                var signature = string.Create(CultureInfo.InvariantCulture, $"archive|{set.First}|{size}|{modified.Ticks}");
                if (!stable || set.Volumes.Any(HasPartialMarker) || _failedArchives.Contains(signature) || Processed.Contains(signature))
                {
                    continue;
                }

                try
                {
                    if (set.Problem is not null)
                    {
                        throw new InvalidDataException(set.Problem);
                    }

                    if (ExtractArchive(set, config, cancellationToken))
                    {
                        Processed.Add(signature);
                        SaveProcessed();
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Archive abîmée ou chiffrée : nouvel essai seulement si elle change ou en lancement manuel.
                    _failedArchives.Add(signature);
                    var reason = ex is CryptographicException ? "protégée par mot de passe" : ex.Message;
                    ReportOnce(set.First, "archive non extraite : " + reason);
                }
            }
        }

        foreach (var gone in _seenArchives.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _seenArchives.Remove(gone);
            _reported.RemoveWhere(r => r.StartsWith(gone + "|", StringComparison.Ordinal));
        }
    }

    /// <returns>Vrai si l'archive est traitée et ne doit plus être examinée.</returns>
    private bool ExtractArchive(ArchiveSet set, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var work = Path.Combine(set.Volumes[0].DirectoryName!, set.Stem + WorkSuffix);
        var targets = new Dictionary<string, (string Path, long Size)>();
        using (var archive = ArchiveFactory.OpenArchive(set.Volumes.ToArray()))
        {
            var entries = archive.Entries.Where(e => !e.IsDirectory && !string.IsNullOrEmpty(e.Key)).ToList();
            var videos = entries
                .Where(e => VideoExtensions.Contains(Path.GetExtension(e.Key!))
                    && e.Size > 0
                    && e.Size >= MinimumSize(config)
                    && !IsSample(EntryName(e.Key!), EntryFolder(e.Key!), e.Size))
                .ToList();
            if (videos.Count == 0)
            {
                _logger.LogInformation("Tri Auto : aucune vidéo à extraire dans {Path}", set.First);
                return true;
            }

            var prefixes = videos.Select(v => v.Key![..^Path.GetExtension(v.Key!).Length] + ".").ToList();
            var wanted = videos.Concat(entries.Where(e => config.MoveSubtitles
                && e.Size > 0
                && SubtitleExtensions.Contains(Path.GetExtension(e.Key!))
                && prefixes.Any(p => e.Key!.StartsWith(p, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (wanted.Any(e => e.IsEncrypted))
            {
                throw new InvalidDataException("protégée par mot de passe");
            }

            if (config.DryRun)
            {
                ReportOnce(set.First, "[simulation] serait extraite : " + string.Join(", ", videos.Select(v => EntryName(v.Key!))));
                return false;
            }

            var total = wanted.Sum(e => e.Size);
            if (!HasSpace(set.Volumes[0].DirectoryName!, total))
            {
                ReportOnce(set.First, "espace disque insuffisant pour extraire l'archive");
                return false;
            }

            foreach (var entry in wanted)
            {
                targets.TryAdd(entry.Key!, (EntryTarget(work, entry.Key!), entry.Size));
            }

            _logger.LogInformation("Tri Auto : extraction de {Path}", set.First);
            try
            {
                var remaining = new HashSet<string>(targets.Keys);
                if (archive.IsSolid || archive.Type == ArchiveType.SevenZip)
                {
                    // Ces formats doivent être lus dans l'ordre.
                    using var reader = archive.ExtractAllEntries();
                    while (remaining.Count > 0 && reader.MoveToNextEntry())
                    {
                        var key = reader.Entry.Key;
                        if (key is not null && !reader.Entry.IsDirectory && remaining.Remove(key))
                        {
                            using var stream = reader.OpenEntryStream();
                            WriteEntry(stream, targets[key].Path, targets[key].Size, cancellationToken);
                        }
                    }
                }
                else
                {
                    foreach (var entry in wanted)
                    {
                        if (remaining.Remove(entry.Key!))
                        {
                            using var stream = entry.OpenEntryStream();
                            WriteEntry(stream, targets[entry.Key!].Path, targets[entry.Key!].Size, cancellationToken);
                        }
                    }
                }

                if (remaining.Count > 0)
                {
                    throw new InvalidDataException("contenu incomplet");
                }
            }
            catch
            {
                foreach (var target in targets.Values)
                {
                    File.Delete(target.Path + TempSuffix);
                    DeleteEmptyParents(Path.GetDirectoryName(target.Path), set.Volumes[0].DirectoryName!);
                }

                throw;
            }
        }

        // Tout est extrait et contrôlé : les fichiers prennent leur vrai nom.
        foreach (var target in targets.Values)
        {
            File.Move(target.Path + TempSuffix, target.Path, true);
        }

        if (config.DeleteArchives)
        {
            foreach (var volume in set.Volumes)
            {
                try
                {
                    volume.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Tri Auto : archive non supprimée {Path} : {Message}", volume.FullName, ex.Message);
                }
            }
        }

        return true;
    }

    private static void WriteEntry(Stream source, string target, long size, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var output = new FileStream(target + TempSuffix, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[1 << 20];
        long written = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            written += read;
            if (written > size)
            {
                throw new InvalidDataException("taille supérieure à celle annoncée");
            }

            output.Write(buffer, 0, read);
        }

        if (written != size)
        {
            throw new InvalidDataException("fichier incomplet dans l'archive");
        }
    }

    /// <summary>Chemin sûr : une archive piégée ("../..") ne peut pas écrire hors du dossier de travail.</summary>
    private static string EntryTarget(string work, string key)
    {
        var parts = key.Split('/', '\\').Select(SafeName).Where(p => p.Length > 0).ToArray();
        var target = Path.GetFullPath(Path.Combine(work, Path.Combine(parts)));
        if (parts.Length == 0 || SamePath(target, work) || !IsInside(target, work))
        {
            throw new InvalidDataException("nom de fichier refusé : " + key);
        }

        return target;
    }

    private static string EntryName(string key) => key.Split('/', '\\')[^1];

    private static string? EntryFolder(string key) => key.Split('/', '\\').Reverse().Skip(1).FirstOrDefault();

    internal static bool HasSpace(string folder, long needed)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace > needed + (200L * 1024 * 1024);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Partage réseau sans information : on tente, l'extraction échouera proprement si le disque est plein.
            return true;
        }
    }

    private static DirectoryInfo? WorkFolder(FileInfo file, string root)
    {
        for (var dir = file.Directory; dir is not null && !SamePath(dir.FullName, root) && IsInside(dir.FullName, root); dir = dir.Parent)
        {
            if (dir.Name.EndsWith(WorkSuffix, StringComparison.Ordinal))
            {
                return dir;
            }
        }

        return null;
    }

    private static bool IsStable(Dictionary<string, Observation> observations, string path, long size, DateTime modified, DateTime now, TimeSpan delay, bool manual)
    {
        if (!observations.TryGetValue(path, out var seen) || seen.Size != size || seen.Modified != modified)
        {
            seen = new Observation(size, modified, now);
            observations[path] = seen;
        }

        return now - seen.Since >= delay || (manual && now - modified >= delay);
    }

    private static TimeSpan Stability(PluginConfiguration config) => TimeSpan.FromSeconds(Math.Max(10, config.StabilitySeconds));

    private static long MinimumSize(PluginConfiguration config) => Math.Max(0, config.MinimumSizeMb) * 1024L * 1024L;

    private static bool HasPartialMarker(FileInfo file) => PartialSuffixes.Any(s => File.Exists(file.FullName + s));

    private bool Process(string root, FileInfo file, PluginConfiguration config)
    {
        var source = file.FullName;
        var work = WorkFolder(file, root);

        // Une vidéo extraite est notre propre copie : elle est toujours déplacée.
        var operation = work is null ? config.Operation : FileOperation.Move;
        var keepsSource = operation != FileOperation.Move;
        var signature = string.Create(CultureInfo.InvariantCulture, $"{source}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
        if (keepsSource && Processed.Contains(signature))
        {
            return false;
        }

        var folder = Destination(root, file, config);
        if (folder is null)
        {
            return false;
        }

        var target = Path.Combine(folder, file.Name);
        if (File.Exists(target))
        {
            if (!keepsSource || new FileInfo(target).Length != file.Length)
            {
                ReportOnce(source, "existe déjà à destination, rien n'est écrasé : " + target);
            }

            return false;
        }

        if (config.DryRun)
        {
            ReportOnce(source, "[simulation] irait dans " + target);
            return false;
        }

        var subtitles = config.MoveSubtitles ? FindSubtitles(file) : new List<FileInfo>();
        Directory.CreateDirectory(folder);
        Transfer(source, target, operation);
        _logger.LogInformation("Tri Auto : {Source} -> {Target}", source, target);

        foreach (var subtitle in subtitles)
        {
            var subtitleTarget = Path.Combine(folder, subtitle.Name);
            try
            {
                if (!File.Exists(subtitleTarget))
                {
                    Transfer(subtitle.FullName, subtitleTarget, operation);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Tri Auto : sous-titre non rangé {Path} : {Message}", subtitle.FullName, ex.Message);
            }
        }

        if (keepsSource)
        {
            Processed.Add(signature);
            SaveProcessed();
        }
        else if (config.DeleteEmptyFolders)
        {
            DeleteEmptyParents(file.DirectoryName, root);
        }
        else if (work?.Parent is not null)
        {
            DeleteEmptyParents(file.DirectoryName, work.Parent.FullName);
        }

        return true;
    }

    private string? Destination(string root, FileInfo file, PluginConfiguration config)
    {
        var parents = new List<string>();
        for (var dir = file.Directory; dir is not null && !SamePath(dir.FullName, root) && IsInside(dir.FullName, root); dir = dir.Parent)
        {
            if (!dir.Name.EndsWith(WorkSuffix, StringComparison.Ordinal))
            {
                parents.Add(dir.Name);
                continue;
            }

            // Le nom de l'archive n'aide que s'il est parlant ("Dark.S01.rar", pas "xyz.rar").
            var stem = dir.Name[..^WorkSuffix.Length];
            if (NameParser.IsInformative(stem) || SamePath(dir.Parent!.FullName, root))
            {
                parents.Add(stem);
            }
        }

        var parsed = NameParser.Parse(Path.GetFileNameWithoutExtension(file.Name), parents, Lines(config.AnimeGroups));
        parsed = ApplyAlias(parsed, config);
        var folderName = SafeName(parsed.Year is null ? parsed.Title : $"{parsed.Title} ({parsed.Year})");

        if (parsed.Kind == MediaKind.Unknown || folderName.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(config.UnknownPath))
            {
                ReportOnce(file.FullName, "nom non reconnu, laissé en place");
                return null;
            }

            return CheckRoot(config.UnknownPath, "non reconnus", file);
        }

        var forcedAnime = Lines(config.AnimeTitles).Any(t => SameTitle(NameParser.SplitYear(t), (parsed.Title, parsed.Year)));

        if (parsed.Kind == MediaKind.Movie)
        {
            var anime = (forcedAnime || parsed.AnimeHint) && !string.IsNullOrWhiteSpace(config.AnimeMoviesPath);
            var moviesRoot = CheckRoot(anime ? config.AnimeMoviesPath : config.MoviesPath, "films", file);
            return moviesRoot is null ? null : FindExisting(moviesRoot, parsed) ?? Path.Combine(moviesRoot, folderName);
        }

        var hasAnimeRoot = !string.IsNullOrWhiteSpace(config.AnimePath);
        var inAnime = hasAnimeRoot ? FindExisting(config.AnimePath, parsed) : null;
        var inSeries = string.IsNullOrWhiteSpace(config.SeriesPath) ? null : FindExisting(config.SeriesPath, parsed);

        // Un dossier existant l'emporte sur les indices trouvés dans le nom.
        var isAnime = hasAnimeRoot && (forcedAnime || inAnime is not null || (inSeries is null && parsed.AnimeHint));
        var showsRoot = CheckRoot(isAnime ? config.AnimePath : config.SeriesPath, isAnime ? "animes" : "séries", file);
        if (showsRoot is null)
        {
            return null;
        }

        var show = (isAnime ? inAnime : inSeries) ?? Path.Combine(showsRoot, folderName);
        return Path.Combine(show, SeasonFolder(show, parsed.Season, config.SeasonFolderFormat));
    }

    private string? CheckRoot(string path, string label, FileInfo file)
    {
        // On ne crée jamais la racine : si elle manque, c'est souvent un disque non monté.
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            ReportOnce(file.FullName, $"dossier « {label} » non configuré ou introuvable");
            return null;
        }

        return FullPath(path);
    }

    private static ParsedName ApplyAlias(ParsedName parsed, PluginConfiguration config)
    {
        if (parsed.Kind == MediaKind.Unknown)
        {
            return parsed;
        }

        foreach (var line in Lines(config.Aliases))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0 && SameTitle(NameParser.SplitYear(line[..separator]), (parsed.Title, parsed.Year)))
            {
                var (title, year) = NameParser.SplitYear(line[(separator + 1)..]);
                return title.Length == 0 ? parsed : parsed with { Title = title, Year = year ?? parsed.Year };
            }
        }

        return parsed;
    }

    private static string? FindExisting(string root, ParsedName parsed)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        string? loose = null;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var candidate = NameParser.SplitYear(Path.GetFileName(dir));
            if (!SameTitle(candidate, (parsed.Title, parsed.Year)))
            {
                continue;
            }

            if (candidate.Year == parsed.Year)
            {
                return dir;
            }

            loose ??= dir;
        }

        return loose;
    }

    private static bool SameTitle((string Title, int? Year) a, (string Title, int? Year) b)
    {
        var key = NameParser.Normalize(a.Title);
        return key.Length > 0
            && key == NameParser.Normalize(b.Title)
            && (a.Year is null || b.Year is null || a.Year == b.Year);
    }

    private static string SeasonFolder(string show, int season, string format)
    {
        if (Directory.Exists(show))
        {
            var pattern = new Regex($@"^(?:season|saison|s)[\s._-]*0*{season}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var dir in Directory.EnumerateDirectories(show))
            {
                var name = Path.GetFileName(dir);
                if (pattern.IsMatch(name))
                {
                    return name;
                }
            }
        }

        var number = season.ToString("00", CultureInfo.InvariantCulture);
        var result = format.Contains("{0}", StringComparison.Ordinal)
            ? SafeName(format.Replace("{0}", number, StringComparison.Ordinal))
            : string.Empty;
        return result.Length == 0 ? "Season " + number : result;
    }

    private void Transfer(string source, string target, FileOperation operation)
    {
        if (operation == FileOperation.Hardlink)
        {
            if (HardLink.TryCreate(source, target))
            {
                return;
            }

            _logger.LogWarning("Tri Auto : lien physique impossible (disques différents ?), copie de {Source}", source);
        }

        // Nom temporaire : Jellyfin ne voit jamais un fichier à moitié copié.
        var temp = target + TempSuffix;
        if (operation == FileOperation.Move)
        {
            File.Move(source, temp, true);
            try
            {
                File.Move(temp, target, false);
            }
            catch (IOException)
            {
                File.Move(temp, source, false);
                throw;
            }

            return;
        }

        File.Copy(source, temp, true);
        File.Move(temp, target, false);
    }

    private static List<FileInfo> FindSubtitles(FileInfo video)
    {
        var prefix = Path.GetFileNameWithoutExtension(video.Name) + ".";
        return video.Directory is null
            ? new List<FileInfo>()
            : video.Directory.EnumerateFiles()
                .Where(f => SubtitleExtensions.Contains(f.Extension) && f.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    private void DeleteEmptyParents(string? directory, string root)
    {
        try
        {
            while (directory is not null
                && !SamePath(directory, root)
                && IsInside(directory, root)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                var parent = Path.GetDirectoryName(directory);
                Directory.Delete(directory, false);
                directory = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Tri Auto : dossier vide non supprimé : {Message}", ex.Message);
        }
    }

    // Mémorise les fichiers copiés ou liés, pour ne pas recréer un média supprimé depuis.
    private HashSet<string> Processed
    {
        get
        {
            if (_processed is null)
            {
                try
                {
                    _processed = File.Exists(ProcessedFile)
                        ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(ProcessedFile))
                        : null;
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    _logger.LogWarning("Tri Auto : historique illisible : {Message}", ex.Message);
                }

                _processed ??= new HashSet<string>();
            }

            return _processed;
        }
    }

    private static string ProcessedFile => Plugin.Instance!.HistoryFile;

    private void SaveProcessed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProcessedFile)!);
        File.WriteAllText(ProcessedFile, JsonSerializer.Serialize(Processed));
    }

    private void ReportOnce(string path, string message)
    {
        if (_reported.Add(path + "|" + message))
        {
            _logger.LogWarning("Tri Auto : {Path} : {Message}", path, message);
        }
    }

    private static bool IsSample(string name, string? folder, long size)
        => size < 200L * 1024 * 1024
            && (Regex.IsMatch(name, @"(?<![a-z])sample(?![a-z])", RegexOptions.IgnoreCase)
                || string.Equals(folder, "sample", StringComparison.OrdinalIgnoreCase));

    internal static List<string> Lines(string? value)
        => (value ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    internal static string SafeName(string value)
    {
        // Caractères interdits sous Windows, retirés partout (partages réseau).
        var cleaned = Regex.Replace(value, @"[<>:""/\\|?*\x00-\x1F]", " ");
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', '.');
    }

    internal static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    private static bool SamePath(string a, string b) => string.Equals(FullPath(a), FullPath(b), PathComparison);

    private static bool IsInside(string path, string root)
        => SamePath(path, root)
            || FullPath(path).StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, PathComparison);

    private sealed record Observation(long Size, DateTime Modified, DateTime Since);

    private static class HardLink
    {
        public static bool TryCreate(string source, string target)
            => OperatingSystem.IsWindows() ? CreateHardLinkW(target, source, IntPtr.Zero) : Link(source, target) == 0;

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string target);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string target, string source, IntPtr security);
    }
}
