using System.Net;
using Jellyfin.Plugin.TriAuto.Downloads;
using Jellyfin.Plugin.TriAuto.Services;
using Jellyfin.Plugin.TriAuto.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TriAuto;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SorterService>();
        serviceCollection.AddHostedService<WatcherService>();

        // Client sans décompression automatique, sinon la reprise et le contrôle de taille sont faussés.
        serviceCollection.AddHttpClient(DownloadManager.ClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(60);
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Jellyfin-TriAuto");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(30)
            });
        serviceCollection.AddSingleton<OneFichier>();
        serviceCollection.AddSingleton<DownloadManager>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<DownloadManager>());
        serviceCollection.AddSingleton<IStartupFilter, HomeButtonFilter>();
    }
}
