namespace MelodyBrain.Api.Downloads;

public sealed class DownloadBudget
{
    private readonly HashSet<long> _reserved = new();

    public DownloadBudget(int limit)
    {
        Limit = Math.Clamp(limit, 0, 1_000);
    }

    public int Limit { get; }
    public int Used { get; private set; }
    public int Remaining => Math.Max(0, Limit - Used);

    public bool TryReserve(long trackId)
    {
        if (Remaining <= 0 || !_reserved.Add(trackId))
        {
            return false;
        }
        Used++;
        return true;
    }
}
