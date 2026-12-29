using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.TriAuto.Services;

/// <summary>Permet un lancement manuel depuis Tableau de bord > Tâches planifiées.</summary>
public class SortTask : IScheduledTask
{
    private readonly SorterService _sorter;

    public SortTask(SorterService sorter)
    {
        _sorter = sorter;
    }

    public string Name => "Trier les téléchargements";

    public string Key => "TriAutoSort";

    public string Description => "Range les fichiers terminés dans les dossiers films, séries et animes.";

    public string Category => "Tri Auto";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _sorter.RunAsync(true, progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
}
