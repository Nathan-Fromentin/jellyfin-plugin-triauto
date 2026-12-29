using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TriAuto.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TriAuto.Services;

/// <summary>Analyse les dossiers surveillés et range les fichiers terminés.</summary>
public sealed class SorterService
{
    private const string TempSuffix = ".triauto-tmp";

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
        var stability = TimeSpan.FromSeconds(Math.Max(10, config.StabilitySeconds));
        var now = DateTime.UtcNow;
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

            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                if (!VideoExtensions.Contains(file.Extension)
                    || destinations.Any(d => IsInside(file.FullName, d))
                    || PartialSuffixes.Any(s => File.Exists(file.FullName + s)))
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

                if (size < Math.Max(0, config.MinimumSizeMb) * 1024L * 1024L || size == 0 || IsSample(file, size))
                {
                    continue;
                }

                current.Add(file.FullName);
                if (!_seen.TryGetValue(file.FullName, out var seen) || seen.Size != size || seen.Modified != modified)
                {
                    seen = new Observation(size, modified, now);
                    _seen[file.FullName] = seen;
                }

                if (now - seen.Since >= stability || (manual && now - modified >= stability))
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

    private bool Process(string root, FileInfo file, PluginConfiguration config)
    {
        var source = file.FullName;
        var keepsSource = config.Operation != FileOperation.Move;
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
        Transfer(source, target, config.Operation);
        _logger.LogInformation("Tri Auto : {Source} -> {Target}", source, target);

        foreach (var subtitle in subtitles)
        {
            var subtitleTarget = Path.Combine(folder, subtitle.Name);
            try
            {
                if (!File.Exists(subtitleTarget))
                {
                    Transfer(subtitle.FullName, subtitleTarget, config.Operation);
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

        return true;
    }

    private string? Destination(string root, FileInfo file, PluginConfiguration config)
    {
        var parents = new List<string>();
        for (var dir = file.Directory; dir is not null && !SamePath(dir.FullName, root) && IsInside(dir.FullName, root); dir = dir.Parent)
        {
            parents.Add(dir.Name);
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

    private static bool IsSample(FileInfo file, long size)
        => size < 200L * 1024 * 1024
            && (Regex.IsMatch(file.Name, @"(?<![a-z])sample(?![a-z])", RegexOptions.IgnoreCase)
                || string.Equals(file.Directory?.Name, "sample", StringComparison.OrdinalIgnoreCase));

    private static List<string> Lines(string? value)
        => (value ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    private static string SafeName(string value)
    {
        // Caractères interdits sous Windows, retirés partout (partages réseau).
        var cleaned = Regex.Replace(value, @"[<>:""/\\|?*\x00-\x1F]", " ");
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', '.');
    }

    private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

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
