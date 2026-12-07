using MediaBrowser.Model.Tasks;
using MelodyBrain.JellyfinPlugin.Services;

namespace MelodyBrain.JellyfinPlugin.Tasks;

public sealed class ProcessPendingActionsScheduledTask : IScheduledTask
{
    private readonly PlaylistActionApplier _actionApplier;
    private DateTimeOffset _lastMixRefresh = DateTimeOffset.MinValue;

    public ProcessPendingActionsScheduledTask(PlaylistActionApplier actionApplier)
    {
        _actionApplier = actionApplier;
    }

    public string Name => "Apply Pending MelodyBrain Playlist Actions";

    public string Key => "MelodyBrainPendingActions";

    public string Description =>
        "Applies pending Extend, Smart Shuffle, Undo, and scheduled mix updates queued from MelodyBrain.";

    public string Category => "MelodyBrain";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        await _actionApplier.ProcessPendingActionsAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(60);
        var now = DateTimeOffset.UtcNow;
        if (now - _lastMixRefresh >= TimeSpan.FromHours(6))
        {
            await _actionApplier.RefreshScheduledMixesAsync(cancellationToken).ConfigureAwait(false);
            _lastMixRefresh = now;
        }
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromMinutes(2).Ticks,
            },
        ];
    }
}
