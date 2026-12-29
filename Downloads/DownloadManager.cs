using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TriAuto.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TriAuto.Downloads;

/// <summary>File d'attente des téléchargements, avec reprise après coupure ou redémarrage.</summary>
public sealed class DownloadManager : BackgroundService
{
    public const string ClientName = "TriAuto";

    private const int MaxAttempts = 6;
    private const int MaxLinks = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Regex Links = new(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _http;
    private readonly OneFichier _oneFichier;
    private readonly ILogger<DownloadManager> _logger;
    private readonly object _sync = new();
    private readonly List<DownloadItem> _items = new();
    private readonly Dictionary<string, Running> _running = new();

    public DownloadManager(IHttpClientFactory http, OneFichier oneFichier, ILogger<DownloadManager> logger)
    {
        _http = http;
        _oneFichier = oneFichier;
        _logger = logger;
        Load();
    }

    public List<DownloadView> List()
    {
        lock (_sync)
        {
            return _items.Select(i => new DownloadView(
                i.Id,
                DisplayName(i),
                HostOf(i.Url),
                i.Package,
                i.Size,
                i.Received,
                _running.TryGetValue(i.Id, out var r) ? r.Speed : 0,
                i.Status.ToString(),
                i.Message)).ToList();
        }
    }

    /// <returns>Nombre de liens ajoutés.</returns>
    public int Add(string text, string? package, string? password)
    {
        var urls = Links.Matches(text)
            .Select(m => m.Value.TrimEnd('.', ',', ';', ')', ']'))
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out _))
            .Distinct()
            .Take(MaxLinks);
        var added = 0;
        lock (_sync)
        {
            foreach (var url in urls)
            {
                if (_items.Any(i => i.Url == url && i.Status != DownloadStatus.Done))
                {
                    continue;
                }

                _items.Add(new DownloadItem
                {
                    Url = url,
                    Package = SorterService.SafeName(package ?? string.Empty),
                    Password = string.IsNullOrEmpty(password) ? null : password
                });
                added++;
            }

            Save();
        }

        return added;
    }

    public bool Pause(string id)
    {
        lock (_sync)
        {
            var item = _items.Find(i => i.Id == id);
            if (item is null || item.Status is not (DownloadStatus.Queued or DownloadStatus.Downloading))
            {
                return false;
            }

            item.Status = DownloadStatus.Paused;
            item.Message = string.Empty;
            Stop(id);
            Save();
            return true;
        }
    }

    public bool Resume(string id)
    {
        lock (_sync)
        {
            var item = _items.Find(i => i.Id == id);
            if (item is null || item.Status is DownloadStatus.Done or DownloadStatus.Downloading)
            {
                return false;
            }

            item.Status = DownloadStatus.Queued;
            item.Message = string.Empty;
            item.Attempts = 0;
            item.RetryAt = null;
            Save();
            return true;
        }
    }

    /// <summary>Retire un lien de la liste. Un fichier terminé reste sur le disque.</summary>
    public bool Remove(string id)
    {
        lock (_sync)
        {
            var item = _items.Find(i => i.Id == id);
            if (item is null)
            {
                return false;
            }

            _items.Remove(item);
            Stop(id);

            // Si le téléchargement est en cours, il efface lui-même son fichier partiel en s'arrêtant.
            if (!_running.ContainsKey(id))
            {
                DeletePart(item);
            }

            Save();
            return true;
        }
    }

    public void ClearDone()
    {
        lock (_sync)
        {
            _items.RemoveAll(i => i.Status == DownloadStatus.Done);
            Save();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    StartNext(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Tri Auto : erreur du gestionnaire de téléchargement");
                }

                await Task.Delay(1000, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }

        Task[] tasks;
        lock (_sync)
        {
            tasks = _running.Values.Select(r => r.Task).ToArray();
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void StartNext(CancellationToken stoppingToken)
    {
        lock (_sync)
        {
            var max = Math.Clamp(Plugin.Instance?.Configuration.MaxDownloads ?? 2, 1, 5);
            foreach (var item in _items)
            {
                if (_running.Count >= max)
                {
                    return;
                }

                if (item.Status != DownloadStatus.Queued || item.RetryAt > DateTime.UtcNow || _running.ContainsKey(item.Id))
                {
                    continue;
                }

                if (_oneFichier.OneAtATime && OneFichier.Matches(item.Url)
                    && _items.Any(i => _running.ContainsKey(i.Id) && OneFichier.Matches(i.Url)))
                {
                    continue;
                }

                item.Status = DownloadStatus.Downloading;
                item.Message = string.Empty;
                var running = new Running(CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                _running[item.Id] = running;
                running.Task = Task.Run(() => RunAsync(item, running, stoppingToken), CancellationToken.None);
            }
        }
    }

    private async Task RunAsync(DownloadItem item, Running running, CancellationToken stoppingToken)
    {
        string? error = null;
        TimeSpan? retry = null;
        var counts = true;
        var before = item.Received;
        try
        {
            await DownloadAsync(item, running, running.Cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (running.Cancel.IsCancellationRequested)
        {
            // Pause, suppression ou arrêt du serveur.
        }
        catch (DownloadException ex)
        {
            error = ex.Message;
        }
        catch (RetryLaterException ex)
        {
            error = ex.Message;
            retry = ex.Delay;
            counts = ex.IsFailure;
        }
        catch (UnauthorizedAccessException)
        {
            error = "Jellyfin n'a pas le droit d'écrire dans le dossier de téléchargement";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            error = ex switch
            {
                OperationCanceledException => "Le serveur ne répond plus",
                HttpRequestException => "Connexion au serveur impossible",
                HttpIOException => "Connexion interrompue",
                _ => ex.Message
            };
            retry = TimeSpan.Zero;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tri Auto : téléchargement impossible");
            error = ex.Message;
        }

        lock (_sync)
        {
            _running.Remove(item.Id);
            running.Cancel.Dispose();
            if (!_items.Contains(item))
            {
                DeletePart(item);
                return;
            }

            if (error is not null && item.Status == DownloadStatus.Downloading)
            {
                if (!counts)
                {
                    item.Attempts = 0;
                }

                Fail(item, error, retry, item.Received > before);
            }
            else if (item.Status == DownloadStatus.Downloading)
            {
                item.Status = stoppingToken.IsCancellationRequested && !running.Completed ? DownloadStatus.Queued : DownloadStatus.Done;
            }

            Save();
        }
    }

    private void Fail(DownloadItem item, string error, TimeSpan? retry, bool progressed)
    {
        item.Attempts = progressed ? 1 : item.Attempts + 1;
        if (retry is null || item.Attempts >= MaxAttempts)
        {
            item.Status = DownloadStatus.Failed;
            item.Message = error;
            _logger.LogWarning("Tri Auto : téléchargement échoué {Name} : {Message}", DisplayName(item), error);
            return;
        }

        var delay = retry.Value > TimeSpan.Zero ? retry.Value : TimeSpan.FromSeconds(10 * Math.Pow(3, item.Attempts - 1));
        item.Status = DownloadStatus.Queued;
        item.RetryAt = DateTime.UtcNow + delay;
        item.Message = error + ". Nouvel essai dans " + (delay.TotalMinutes >= 1 ? (int)Math.Ceiling(delay.TotalMinutes) + " min" : (int)delay.TotalSeconds + " s");
        _logger.LogInformation("Tri Auto : {Name} : {Message}", DisplayName(item), item.Message);
    }

    private async Task DownloadAsync(DownloadItem item, Running running, CancellationToken cancellationToken)
    {
        if (item.Folder.Length == 0)
        {
            var root = TargetRoot();
            item.Folder = item.Package.Length == 0 ? root : Path.Combine(root, item.Package);
        }
        else if (!Directory.Exists(item.Package.Length == 0 ? item.Folder : Path.GetDirectoryName(item.Folder)))
        {
            throw new DownloadException("Dossier de téléchargement introuvable (disque non monté ?)");
        }

        Directory.CreateDirectory(item.Folder);
        var link = OneFichier.Matches(item.Url)
            ? await _oneFichier.ResolveAsync(item.Url, item.Password, Plugin.Instance!.Configuration, cancellationToken).ConfigureAwait(false)
            : new ResolvedLink(new Uri(item.Url));
        var source = link.Address;

        var part = PartPath(item);
        var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        using var response = link.Response ?? await SendAsync(source, item, offset, cancellationToken).ConfigureAwait(false);
        var resumed = response.StatusCode == HttpStatusCode.PartialContent;
        CheckResponse(response, source);

        long? total = resumed ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength;
        if (resumed && (response.Content.Headers.ContentRange?.From != offset || (item.Size > 0 && total != item.Size)))
        {
            // Le fichier distant a changé : on repart de zéro au prochain essai.
            DeletePart(item);
            throw new RetryLaterException("Le fichier a changé sur le serveur", TimeSpan.FromSeconds(5));
        }

        offset = resumed ? offset : 0;
        lock (_sync)
        {
            item.FileName = NameOf(response, source);
            item.Size = total ?? 0;
            item.Received = offset;
            item.Validator = ValidatorOf(response);
            Save();
        }

        if (total is not null && !SorterService.HasSpace(item.Folder, total.Value - offset))
        {
            throw new DownloadException("Espace disque insuffisant");
        }

        await CopyAsync(response, part, resumed, item, running, cancellationToken).ConfigureAwait(false);
        if (total is not null && item.Received != total)
        {
            throw new IOException("Connexion interrompue");
        }

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = FreeName(item.Folder, item.FileName);
            File.Move(part, target, false);
            item.FileName = Path.GetFileName(target);
            item.Size = item.Received;
            running.Completed = true;
        }

        _logger.LogInformation("Tri Auto : téléchargement terminé {Name}", item.FileName);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri source, DownloadItem item, long offset, CancellationToken cancellationToken)
    {
        var client = _http.CreateClient(ClientName);
        var request = new HttpRequestMessage(HttpMethod.Get, source);

        // Reprise seulement si l'on peut vérifier qu'il s'agit du même fichier.
        if (offset > 0 && (item.Validator is not null || item.Size > 0))
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (item.Validator is not null && !OneFichier.Matches(item.Url))
            {
                request.Headers.TryAddWithoutValidation("If-Range", item.Validator);
            }
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return response;
        }

        response.Dispose();
        return await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, source), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckResponse(HttpResponseMessage response, Uri source)
    {
        var code = (int)response.StatusCode;
        if (code == 429 || code >= 500)
        {
            var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            throw new RetryLaterException("Serveur occupé (HTTP " + code + ")", delay < TimeSpan.FromHours(6) ? delay + TimeSpan.FromSeconds(1) : TimeSpan.FromHours(6));
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new DownloadException(code switch
            {
                401 or 403 => "Accès refusé par le serveur (HTTP " + code + ")",
                404 or 410 => "Fichier introuvable (HTTP " + code + ")",
                _ => "Réponse inattendue du serveur (HTTP " + code + ")"
            });
        }

        var type = response.Content.Headers.ContentType?.MediaType;
        if (response.Content.Headers.ContentDisposition is null
            && string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase)
            && !source.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException("Ce lien ouvre une page web, pas un fichier");
        }
    }

    private async Task CopyAsync(HttpResponseMessage response, string part, bool append, DownloadItem item, Running running, CancellationToken cancellationToken)
    {
        var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (input.ConfigureAwait(false))
        {
            var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, true);
            await using (output.ConfigureAwait(false))
            {
                var buffer = new byte[1 << 18];
                var clock = Stopwatch.StartNew();
                long recent = 0;
                while (true)
                {
                    // Une connexion muette pendant une minute est abandonnée puis reprise.
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    idle.CancelAfter(TimeSpan.FromMinutes(1));
                    var read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    recent += read;
                    lock (_sync)
                    {
                        item.Received += read;
                        if (clock.ElapsedMilliseconds >= 2000)
                        {
                            running.Speed = recent * 1000 / clock.ElapsedMilliseconds;
                            recent = 0;
                            clock.Restart();
                        }
                    }
                }
            }
        }
    }

    private static string TargetRoot()
    {
        var config = Plugin.Instance!.Configuration;
        var path = string.IsNullOrWhiteSpace(config.DownloadManagerPath)
            ? SorterService.Lines(config.DownloadPaths).FirstOrDefault()
            : config.DownloadManagerPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new DownloadException("Aucun dossier de téléchargement configuré dans les réglages");
        }

        return Directory.Exists(path)
            ? SorterService.FullPath(path)
            : throw new DownloadException("Dossier de téléchargement introuvable : " + path);
    }

    private static string NameOf(HttpResponseMessage response, Uri source)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var final = response.RequestMessage?.RequestUri ?? source;
        var name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Uri.UnescapeDataString(final.Segments[^1]);
        }

        // Le serveur ne choisit que le nom, jamais le dossier.
        name = SorterService.SafeName(name.Split('/', '\\')[^1]);
        if (name.Length == 0)
        {
            return "telechargement";
        }

        var extension = Path.GetExtension(name);
        return name.Length <= 200 ? name : name[..(200 - extension.Length)] + extension;
    }

    private static string FreeName(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        for (var i = 2; File.Exists(target) || Directory.Exists(target); i++)
        {
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        }

        return target;
    }

    private static string? ValidatorOf(HttpResponseMessage response)
        => response.Headers.ETag is { IsWeak: false } tag
            ? tag.ToString()
            : response.Content.Headers.LastModified?.ToString("r", System.Globalization.CultureInfo.InvariantCulture);

    private static string PartPath(DownloadItem item) => Path.Combine(item.Folder, "." + item.Id + ".part");

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static string DisplayName(DownloadItem item)
    {
        if (item.FileName.Length > 0)
        {
            return item.FileName;
        }

        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri))
        {
            return item.Id;
        }

        var name = Uri.UnescapeDataString(uri.Segments[^1]).Trim('/');
        return name.Length > 0 ? name : uri.Host + (OneFichier.Matches(item.Url) ? "/" + uri.Query.Split('&')[0] : string.Empty);
    }

    private void Stop(string id)
    {
        if (_running.TryGetValue(id, out var running))
        {
            running.Cancel.Cancel();
        }
    }

    private void DeletePart(DownloadItem item)
    {
        try
        {
            if (item.Folder.Length > 0)
            {
                File.Delete(PartPath(item));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Tri Auto : fichier partiel non supprimé : {Message}", ex.Message);
        }
    }

    private void Load()
    {
        var file = Plugin.Instance?.DownloadsFile;
        if (file is null || !File.Exists(file))
        {
            return;
        }

        try
        {
            _items.AddRange(JsonSerializer.Deserialize<List<DownloadItem>>(File.ReadAllText(file), Json) ?? new List<DownloadItem>());
            foreach (var item in _items.Where(i => i.Status == DownloadStatus.Downloading))
            {
                item.Status = DownloadStatus.Queued;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogError("Tri Auto : liste des téléchargements illisible : {Message}", ex.Message);
        }
    }

    private void Save()
    {
        var file = Plugin.Instance!.DownloadsFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(_items, Json));
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Tri Auto : liste des téléchargements non enregistrée : {Message}", ex.Message);
        }
    }

    private sealed class Running
    {
        public Running(CancellationTokenSource cancel)
        {
            Cancel = cancel;
        }

        public CancellationTokenSource Cancel { get; }

        public Task Task { get; set; } = Task.CompletedTask;

        public long Speed { get; set; }

        public bool Completed { get; set; }
    }
}
