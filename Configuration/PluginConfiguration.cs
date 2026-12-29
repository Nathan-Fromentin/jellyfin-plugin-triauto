using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TriAuto.Configuration;

public enum FileOperation
{
    Move,
    Copy,
    Hardlink
}

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;

    /// <summary>Simulation : écrit dans les logs ce qui serait fait, sans toucher aux fichiers.</summary>
    public bool DryRun { get; set; }

    /// <summary>Dossiers surveillés, un par ligne.</summary>
    public string DownloadPaths { get; set; } = string.Empty;

    public string MoviesPath { get; set; } = string.Empty;

    public string SeriesPath { get; set; } = string.Empty;

    /// <summary>Vide = les animes vont avec les séries.</summary>
    public string AnimePath { get; set; } = string.Empty;

    /// <summary>Vide = les films d'animation japonais vont avec les films.</summary>
    public string AnimeMoviesPath { get; set; } = string.Empty;

    /// <summary>Vide = les fichiers non reconnus restent en place.</summary>
    public string UnknownPath { get; set; } = string.Empty;

    public FileOperation Operation { get; set; } = FileOperation.Move;

    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Durée sans modification avant de considérer un fichier comme terminé.</summary>
    public int StabilitySeconds { get; set; } = 120;

    public int MinimumSizeMb { get; set; } = 20;

    /// <summary>{0} = numéro de saison sur deux chiffres.</summary>
    public string SeasonFolderFormat { get; set; } = "Season {0}";

    public bool MoveSubtitles { get; set; } = true;

    public bool DeleteEmptyFolders { get; set; }

    /// <summary>Extrait les vidéos des archives RAR, ZIP et 7z.</summary>
    public bool ExtractArchives { get; set; }

    /// <summary>Supprime l'archive après une extraction réussie.</summary>
    public bool DeleteArchives { get; set; }

    public bool ScanLibraryAfterSort { get; set; } = true;

    /// <summary>Dossier du gestionnaire de téléchargement. Vide = premier dossier surveillé.</summary>
    public string DownloadManagerPath { get; set; } = string.Empty;

    public int MaxDownloads { get; set; } = 2;

    public string OneFichierEmail { get; set; } = string.Empty;

    public string OneFichierPassword { get; set; } = string.Empty;

    /// <summary>Si elle est remplie, la clé API est utilisée à la place des identifiants.</summary>
    public string OneFichierApiKey { get; set; } = string.Empty;

    public bool ShowHomeButton { get; set; } = true;

    /// <summary>Titres toujours classés en anime, un par ligne.</summary>
    public string AnimeTitles { get; set; } = string.Empty;

    /// <summary>Équipes de fansub, un par ligne.</summary>
    public string AnimeGroups { get; set; } = "SubsPlease\nErai-raws\nTsundere-Raws\nHorribleSubs\nJudas\nEMBER\nASW";

    /// <summary>Correspondances « titre dans le fichier = nom du dossier », une par ligne.</summary>
    public string Aliases { get; set; } = string.Empty;
}
