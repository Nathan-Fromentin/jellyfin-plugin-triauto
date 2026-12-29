using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TriAuto.Configuration;

namespace Jellyfin.Plugin.TriAuto.Downloads;

/// <summary>Obtient un lien 1fichier, par l'API officielle ou avec les identifiants du compte.</summary>
public sealed class OneFichier : IDisposable
{
    private static readonly Regex Link = new(
        @"^https?://(?:www\.)?(?:1fichier\.com|alterupload\.com|cjoint\.net|desfichiers\.(?:com|net)|dfichiers\.com|megadl\.fr|mesfichiers\.org|piecejointe\.net|pjointe\.com|tenvoi\.com|dl4free\.com)(?<path>/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FileId = new(@"^/\?(?<id>[a-z0-9]{5,20})(?:&.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // L'API bloque les appels trop rapprochés.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private readonly IHttpClientFactory _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly OneFichierSite _site = new();
    private DateTime _next = DateTime.MinValue;

    public OneFichier(IHttpClientFactory http)
    {
        _http = http;
    }

    // Remplaçable uniquement pour les tests automatiques.
    private static string Api => Environment.GetEnvironmentVariable("TRIAUTO_1FICHIER_API") ?? "https://api.1fichier.com/v1";

    public static bool Matches(string url) => Link.IsMatch(url);

    /// <summary>Un seul téléchargement 1fichier à la fois est permis.</summary>
    public bool OneAtATime => _site.FreeMode && string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.OneFichierApiKey);

    public void Dispose()
    {
        _site.Dispose();
        _gate.Dispose();
    }

    public async Task<ResolvedLink> ResolveAsync(string url, string? password, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var id = FileId.Match(Link.Match(url).Groups["path"].Value);
        if (!id.Success)
        {
            throw new DownloadException("Lien 1fichier non pris en charge (les dossiers partagés ne le sont pas)");
        }

        var file = id.Groups["id"].Value.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(config.OneFichierApiKey))
        {
            return new ResolvedLink(await ResolveByApiAsync(file, password, config.OneFichierApiKey, cancellationToken).ConfigureAwait(false));
        }

        if (string.IsNullOrWhiteSpace(config.OneFichierEmail) || string.IsNullOrEmpty(config.OneFichierPassword))
        {
            throw new DownloadException("Compte 1fichier manquant : ajoutez vos identifiants dans les réglages de Tri Auto");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _site.ResolveAsync(file, password, config.OneFichierEmail, config.OneFichierPassword, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Vérifie les identifiants enregistrés, pour le bouton de test.</summary>
    public async Task<string> TestAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.OneFichierApiKey))
        {
            return "Une clé API est enregistrée : elle est utilisée à la place de l'e-mail et du mot de passe. Videz-la pour tester la connexion";
        }

        if (string.IsNullOrWhiteSpace(config.OneFichierEmail) || string.IsNullOrEmpty(config.OneFichierPassword))
        {
            return "Aucun identifiant 1fichier enregistré";
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _site.TestAsync(config.OneFichierEmail, config.OneFichierPassword, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DownloadException or RetryLaterException)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return "Connexion au site 1fichier impossible";
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Uri> ResolveByApiAsync(string file, string? password, string apiKey, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object> { ["url"] = "https://1fichier.com/?" + file };
        if (!string.IsNullOrEmpty(password))
        {
            body["pass"] = password;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var wait = _next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/download/get_token.cgi")
            {
                Content = JsonContent.Create(body)
            };
            if (!request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey.Trim()))
            {
                throw new DownloadException("Clé API 1fichier invalide");
            }

            // Une longueur connue évite l'envoi par blocs, que certains serveurs refusent.
            await request.Content.LoadIntoBufferAsync().ConfigureAwait(false);
            using var response = await _http.CreateClient(DownloadManager.ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Read(text, (int)response.StatusCode);
        }
        finally
        {
            _next = DateTime.UtcNow + Interval;
            _gate.Release();
        }
    }

    private static Uri Read(string text, int code)
    {
        string? status = null, message = null, link = null;
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in json.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
                {
                    switch (p.Name.ToLowerInvariant())
                    {
                        case "status": status = p.Value.GetString(); break;
                        case "message": message = p.Value.GetString(); break;
                        case "url": link = p.Value.GetString(); break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Réponse illisible : traitée ci-dessous d'après le code HTTP.
        }

        if (string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(link, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            return uri;
        }

        message ??= string.Empty;
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);

        if (Has("Flood detected") || Has("locations allowed"))
        {
            throw new RetryLaterException("1fichier demande de patienter", TimeSpan.FromMinutes(5));
        }

        if (Has("IP Locked"))
        {
            throw new RetryLaterException("1fichier a bloqué temporairement cette adresse IP", TimeSpan.FromHours(1));
        }

        if (Has("Not authenticated") || Has("No such user"))
        {
            throw new DownloadException("Clé API 1fichier refusée");
        }

        if (Has("Must be a customer"))
        {
            throw new DownloadException("L'API 1fichier exige un abonnement (Premium ou Access)");
        }

        if (Has("password"))
        {
            throw new DownloadException("Mot de passe du fichier 1fichier manquant ou incorrect");
        }

        if (Has("Resource not found") || code == 404)
        {
            throw new DownloadException("Fichier introuvable ou supprimé chez 1fichier");
        }

        if (message.Length == 0 && (code == 429 || code >= 500))
        {
            throw new RetryLaterException("1fichier ne répond pas correctement (HTTP " + code + ")", TimeSpan.FromMinutes(2));
        }

        throw new DownloadException("1fichier : " + (message.Length > 0 ? message : "réponse inattendue (HTTP " + code + ")"));
    }
}
