using MediaBrowser.Model.Tasks;
using MelodyBrain.JellyfinPlugin.Services;

namespace MelodyBrain.JellyfinPlugin.Tasks;

public sealed class SyncLibraryScheduledTask : IScheduledTask
{
    private readonly LibrarySyncCoordinator _syncCoordinator;

    public SyncLibraryScheduledTask(LibrarySyncCoordinator syncCoordinator)
    {
        _syncCoordinator = syncCoordinator;
    }

    public string Name => "Sync Music Library to MelodyBrain";

    public string Key => "MelodyBrainLibrarySync";

    public string Description =>
        "Pushes read-only audio metadata, playlists, and favorites to your local MelodyBrain Hub without triggering media scans.";

    public string Category => "MelodyBrain";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        await _syncCoordinator.SyncAllAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(6).Ticks,
            },
        ];
    }
}
