using Jellyfin.Plugin.TriAuto.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TriAuto;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        HistoryFile = Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.TriAuto.history.json");
        DownloadsFile = Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.TriAuto.downloads.json");
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>Fichiers déjà copiés ou liés.</summary>
    public string HistoryFile { get; }

    /// <summary>File d'attente des téléchargements.</summary>
    public string DownloadsFile { get; }

    public override string Name => "Tri Auto";

    public override string Description => "Range automatiquement les téléchargements : films, séries et animes.";

    public override Guid Id => Guid.Parse("6f0f7a52-3c1e-4c0b-9a55-8d2b7e41c9d3");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = "Jellyfin.Plugin.TriAuto.Configuration.configPage.html"
        };
        yield return new PluginPageInfo
        {
            Name = "TriAutoDownloads",
            DisplayName = "Téléchargements",
            EmbeddedResourcePath = "Jellyfin.Plugin.TriAuto.Web.downloads.html",
            EnableInMainMenu = true,
            MenuIcon = "download"
        };
    }
}
