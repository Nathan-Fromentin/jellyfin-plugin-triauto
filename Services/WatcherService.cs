using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TriAuto.Services;

/// <summary>
/// Surveille par passages réguliers plutôt que par notifications du système,
/// peu fiables avec Docker et les partages réseau.
/// </summary>
public sealed class WatcherService : BackgroundService
{
    private readonly SorterService _sorter;
    private readonly ILogger<WatcherService> _logger;

    public WatcherService(SorterService sorter, ILogger<WatcherService> logger)
    {
        _sorter = sorter;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var seconds = Math.Clamp(Plugin.Instance?.Configuration.IntervalSeconds ?? 60, 10, 86400);
                await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken).ConfigureAwait(false);

                if (Plugin.Instance?.Configuration.Enabled == true)
                {
                    await _sorter.RunAsync(false, null, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Une erreur imprévue ne doit pas arrêter la surveillance (ni le serveur).
                _logger.LogError(ex, "Tri Auto : échec d'un passage");
            }
        }
    }
}
