using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TriAuto.Downloads;

/// <summary>Lien obtenu : une adresse directe ou, plus rarement, une réponse qui contient déjà le fichier.</summary>
public sealed record ResolvedLink(Uri Address, HttpResponseMessage? Response = null);

/// <summary>
/// Utilise 1fichier avec l'adresse e-mail et le mot de passe du compte, par le formulaire du site.
/// Le déroulé s'inspire de l'extension 1fichier de pyLoad.
/// </summary>
public sealed class OneFichierSite : IDisposable
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
    private const int MaxPage = 4 * 1024 * 1024;

    private static readonly TimeSpan SessionLife = TimeSpan.FromHours(6);
    private static readonly TimeSpan RefusalLife = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1500);

    private static readonly Regex Refused = new(@"Invalid (?:username|email|password)", Opt);
    private static readonly Regex TwoFactor = new(@"two[\s-]?factor|authenticator|name=""(?:otp|tfa|totp|2fa)""", Opt);
    private static readonly Regex PasswordField = new(@"<input[^>]+name=""pass""", Opt);
    private static readonly Regex PlanUntil = new(@"Your plan, until (?<date>\d{4}-\d{2}-\d{2})", Opt);
    private static readonly Regex Offline = new(@"File not found|requested file[^<]{0,300}(?:do(?:es)? not exist|has been deleted)", Opt);
    private static readonly Regex Wait = new(@"You must wait (?<n>\d{1,4}) (?<unit>second|minute|hour)", Opt);
    private static readonly Regex Limit = new(@"Free download in\s*[^\d<]{0,20}(?<n>\d{1,4})\s*(?<unit>second|minute|hour)?", Opt);
    private static readonly Regex Busy = new(@"you can only download one file at|services are in maintenance|temporarily limited due to high demand", Opt);
    private static readonly Regex PremiumOnly = new(@"not possible to unregistered users|need a subscription", Opt);
    private static readonly Regex Ready = new(@"<a[^>]+href=""(?<url>https?://[^""]+)""[^>]*>\s*(?:<[^>]+>\s*)*(?:Start your download|Click here to download)", Opt);
    private static readonly Regex Countdown = new(@"var\s+ct\s*=\s*(?<n>\d{1,3})\b", Opt);
    private static readonly Regex Form = new(@"<form[^>]+action=""[^""]*/\?[^""]*""[^>]*>(?<body>.*?)</form>", Opt);
    private static readonly Regex Input = new(@"<input[^>]*>", Opt);
    private static readonly Regex Attribute = new(@"(?<name>name|value|type)=""(?<value>[^""]*)""", Opt);

    private HttpClient? _client;
    private string _account = string.Empty;
    private DateTime _loggedAt;
    private string _refusedAccount = string.Empty;
    private string _refusedReason = string.Empty;
    private DateTime _refusedAt;
    private DateTime _next = DateTime.MinValue;

    /// <summary>Compte gratuit : 1fichier n'accepte alors qu'un téléchargement à la fois.</summary>
    public bool FreeMode { get; private set; }

    // Remplaçable uniquement pour les tests automatiques.
    private static string Site => Environment.GetEnvironmentVariable("TRIAUTO_1FICHIER_SITE") ?? "https://1fichier.com";

    public async Task<ResolvedLink> ResolveAsync(string id, string? filePassword, string mail, string password, CancellationToken cancellationToken)
    {
        await LoginAsync(mail, password, cancellationToken).ConfigureAwait(false);
        var address = Site + "/?" + id;
        var fields = new Dictionary<string, string> { ["did"] = "0" };
        AddPassword(fields, filePassword);

        var (link, page) = await AskAsync(address, fields, cancellationToken).ConfigureAwait(false);
        if (link is null && !LoggedIn(page) && page.Contains("/login.pl", StringComparison.OrdinalIgnoreCase))
        {
            // Session expirée côté 1fichier : une seule reconnexion.
            Forget();
            await LoginAsync(mail, password, cancellationToken).ConfigureAwait(false);
            (link, page) = await AskAsync(address, fields, cancellationToken).ConfigureAwait(false);
        }

        if (link is not null)
        {
            FreeMode = false;
            return link;
        }

        // Pas de lien immédiat : compte gratuit, on suit le parcours du site en respectant ses délais.
        FreeMode = true;
        CheckPage(page);
        if (Direct(page) is { } first)
        {
            return first;
        }

        var form = Form.Match(page);
        if (!form.Success)
        {
            throw new DownloadException("Page 1fichier non reconnue : le site a peut-être changé");
        }

        if (PasswordField.IsMatch(form.Value) && string.IsNullOrEmpty(filePassword))
        {
            throw new DownloadException("Ce fichier 1fichier demande un mot de passe");
        }

        fields = Hidden(form.Groups["body"].Value);
        AddPassword(fields, filePassword);
        var countdown = Countdown.Match(page);
        if (countdown.Success)
        {
            await Task.Delay(TimeSpan.FromSeconds(int.Parse(countdown.Groups["n"].Value, CultureInfo.InvariantCulture) + 1), cancellationToken).ConfigureAwait(false);
        }

        (link, page) = await AskAsync(address, fields, cancellationToken).ConfigureAwait(false);
        if (link is not null)
        {
            return link;
        }

        CheckPage(page);
        if (Direct(page) is { } second)
        {
            return second;
        }

        throw new DownloadException(PasswordField.IsMatch(page)
            ? "Mot de passe du fichier 1fichier incorrect"
            : "1fichier n'a pas donné de lien de téléchargement");
    }

    /// <summary>Se connecte et décrit le compte, pour le bouton de test.</summary>
    public async Task<string> TestAsync(string mail, string password, CancellationToken cancellationToken)
    {
        Forget();
        _refusedAccount = string.Empty;
        await LoginAsync(mail, password, cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Get, Site + "/console/abo.pl", null, cancellationToken).ConfigureAwait(false);
        var page = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        var plan = PlanUntil.Match(page);
        return plan.Success
            ? "Connexion réussie. Abonnement valable jusqu'au "
                + DateTime.ParseExact(plan.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
            : "Connexion réussie. Aucun abonnement détecté : téléchargements un par un, avec les délais du mode gratuit";
    }

    public void Dispose() => _client?.Dispose();

    private async Task LoginAsync(string mail, string password, CancellationToken cancellationToken)
    {
        mail = mail.Trim();
        var account = mail + "\n" + password;
        if (_client is not null && _account == account && DateTime.UtcNow - _loggedAt < SessionLife)
        {
            return;
        }

        // Ne pas insister avec des identifiants refusés : 1fichier pourrait bloquer le compte ou l'adresse IP.
        if (_refusedAccount == account && DateTime.UtcNow - _refusedAt < RefusalLife)
        {
            throw new DownloadException(_refusedReason);
        }

        Forget();
        var cookies = new CookieContainer();

        // Les textes reconnus sont ceux de la version anglaise du site.
        cookies.Add(new Uri(Site), new Cookie("LG", "en", "/"));
        _client = new HttpClient(new SocketsHttpHandler
        {
            CookieContainer = cookies,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Jellyfin-TriAuto");

        var login = Site + "/login.pl?lg=en";
        using (var first = await SendAsync(HttpMethod.Get, login, null, cancellationToken).ConfigureAwait(false))
        {
            CheckStatus(first);
        }

        var fields = new Dictionary<string, string>
        {
            ["mail"] = mail,
            ["pass"] = password,
            ["lt"] = "on",
            ["purge"] = "off",
            ["valider"] = "OK"
        };
        using var response = await SendAsync(HttpMethod.Post, login, fields, cancellationToken).ConfigureAwait(false);
        var page = response.StatusCode == HttpStatusCode.Forbidden ? string.Empty : await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden || Refused.IsMatch(page))
        {
            Refuse(account, "1fichier a refusé l'adresse e-mail ou le mot de passe");
        }

        CheckStatus(response);
        if (!LoggedIn(page) && TwoFactor.IsMatch(page))
        {
            Refuse(account, "Ce compte 1fichier demande un code de validation : utilisez plutôt la clé API");
        }

        if (!LoggedIn(page) && PasswordField.IsMatch(page))
        {
            Refuse(account, "1fichier n'a pas accepté la connexion");
        }

        _account = account;
        _loggedAt = DateTime.UtcNow;
    }

    private void Refuse(string account, string reason)
    {
        Forget();
        _refusedAccount = account;
        _refusedReason = reason;
        _refusedAt = DateTime.UtcNow;
        throw new DownloadException(reason);
    }

    private void Forget()
    {
        // Pas de Dispose : un téléchargement peut encore lire une réponse de cette session.
        _client = null;
        _account = string.Empty;
        FreeMode = false;
    }

    private async Task<(ResolvedLink? Link, string Page)> AskAsync(string address, Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, address, fields, cancellationToken).ConfigureAwait(false);
        var keep = false;
        try
        {
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var target = new Uri(new Uri(address), location);
                return target.AbsolutePath.EndsWith("/login.pl", StringComparison.OrdinalIgnoreCase)
                    ? (null, "/login.pl")
                    : (Checked(target), string.Empty);
            }

            CheckStatus(response);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.Content.Headers.ContentDisposition is not null || (type is not null && !type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
            {
                keep = true;
                return (new ResolvedLink(new Uri(address), response), string.Empty);
            }

            return (null, await ReadAsync(response, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            if (!keep)
            {
                response.Dispose();
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string address, Dictionary<string, string>? fields, CancellationToken cancellationToken)
    {
        var wait = _next - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var request = new HttpRequestMessage(method, address);
            if (fields is not null)
            {
                request.Content = new FormUrlEncodedContent(fields);
                request.Headers.Referrer = new Uri(address);
            }

            return await _client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _next = DateTime.UtcNow + Interval;
        }
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        await response.Content.LoadIntoBufferAsync(MaxPage).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (code == 429 || code >= 500)
        {
            throw new RetryLaterException("1fichier est indisponible (HTTP " + code + ")", TimeSpan.FromMinutes(5));
        }

        if (code == 404)
        {
            throw new DownloadException("Fichier introuvable ou supprimé chez 1fichier");
        }

        if (code >= 400)
        {
            throw new DownloadException("1fichier a refusé la demande (HTTP " + code + ")");
        }
    }

    private static void CheckPage(string page)
    {
        if (Offline.IsMatch(page))
        {
            throw new DownloadException("Fichier introuvable ou supprimé chez 1fichier");
        }

        if (PremiumOnly.IsMatch(page))
        {
            throw new DownloadException("Ce fichier 1fichier est réservé aux abonnés");
        }

        foreach (var pattern in new[] { Wait, Limit })
        {
            var m = pattern.Match(page);
            if (m.Success)
            {
                var n = Math.Min(int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture), 1440);
                var delay = m.Groups["unit"].Value.ToLowerInvariant() switch
                {
                    "second" => TimeSpan.FromSeconds(n),
                    "hour" => TimeSpan.FromHours(Math.Min(n, 24)),
                    _ => TimeSpan.FromMinutes(n)
                };
                throw new RetryLaterException("Délai du mode gratuit de 1fichier", delay + TimeSpan.FromSeconds(10), false);
            }
        }

        if (Busy.IsMatch(page))
        {
            throw new RetryLaterException("1fichier limite les téléchargements gratuits en ce moment", TimeSpan.FromMinutes(5), false);
        }
    }

    private static ResolvedLink? Direct(string page)
    {
        var m = Ready.Match(page);
        return m.Success ? Checked(new Uri(WebUtility.HtmlDecode(m.Groups["url"].Value))) : null;
    }

    private static ResolvedLink Checked(Uri target)
        => target.Scheme is "http" or "https"
            ? new ResolvedLink(target)
            : throw new DownloadException("1fichier a donné un lien inattendu");

    private static Dictionary<string, string> Hidden(string form)
    {
        var fields = new Dictionary<string, string>();
        foreach (Match input in Input.Matches(form))
        {
            string name = string.Empty, value = string.Empty, type = string.Empty;
            foreach (Match a in Attribute.Matches(input.Value))
            {
                var text = WebUtility.HtmlDecode(a.Groups["value"].Value);
                switch (a.Groups["name"].Value.ToLowerInvariant())
                {
                    case "name": name = text; break;
                    case "value": value = text; break;
                    default: type = text; break;
                }
            }

            // Seulement les champs cachés : "save" ou les cases à cocher changeraient des options.
            if (name.Length > 0 && string.Equals(type, "hidden", StringComparison.OrdinalIgnoreCase) && name != "save")
            {
                fields[name] = value;
            }
        }

        return fields;
    }

    private static void AddPassword(Dictionary<string, string> fields, string? password)
    {
        if (!string.IsNullOrEmpty(password))
        {
            fields["pass"] = password;
        }
    }

    private static bool LoggedIn(string page) => page.Contains("/logout.pl", StringComparison.OrdinalIgnoreCase);
}
