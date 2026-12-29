namespace Jellyfin.Plugin.TriAuto.Downloads;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Done,
    Failed
}

public class DownloadItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Url { get; set; } = string.Empty;

    public string? Password { get; set; }

    /// <summary>Sous-dossier facultatif, qui aide aussi à reconnaître le contenu.</summary>
    public string Package { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    /// <summary>Dossier choisi au premier essai, conservé pour pouvoir reprendre.</summary>
    public string Folder { get; set; } = string.Empty;

    public long Size { get; set; }

    public long Received { get; set; }

    public DownloadStatus Status { get; set; }

    public string Message { get; set; } = string.Empty;

    public int Attempts { get; set; }

    public DateTime? RetryAt { get; set; }

    /// <summary>ETag ou date du fichier distant, pour ne pas reprendre un fichier qui a changé.</summary>
    public string? Validator { get; set; }

    public DateTime Added { get; set; } = DateTime.UtcNow;
}

/// <summary>Vue envoyée à la page : ni mot de passe, ni lien complet.</summary>
public sealed record DownloadView(
    string Id,
    string Name,
    string Host,
    string Package,
    long Size,
    long Received,
    long Speed,
    string Status,
    string Message);

/// <summary>Erreur définitive : un nouvel essai automatique ne servirait à rien.</summary>
public sealed class DownloadException : Exception
{
    public DownloadException(string message)
        : base(message)
    {
    }
}

/// <summary>Erreur passagère, avec un délai imposé avant le prochain essai.</summary>
public sealed class RetryLaterException : Exception
{
    public RetryLaterException(string message, TimeSpan delay, bool isFailure = true)
        : base(message)
    {
        Delay = delay;
        IsFailure = isFailure;
    }

    public TimeSpan Delay { get; }

    /// <summary>Faux pour un délai normal du site, qui ne compte pas comme un échec.</summary>
    public bool IsFailure { get; }
}
