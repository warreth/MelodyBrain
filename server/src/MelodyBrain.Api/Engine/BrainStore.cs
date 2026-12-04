using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Engine;

/// <summary>
/// Read-only model store with reference-counted snapshots. Queries hold a lease
/// for their whole request; a hot-swap publishes a new snapshot atomically and
/// retires the old one only after the last in-flight lease is released.
/// </summary>
public sealed class BrainStore : IDisposable
{
    private readonly SemaphoreSlim _swapLock = new(1, 1);
    private SnapshotHolder _current;
    private int _disposed;

    public BrainStore(string modelPath)
    {
        _current = new SnapshotHolder(BrainSnapshot.Load(modelPath));
    }

    public string InitialPath => _current.Snapshot.RootPath;

    public ModelInfo CurrentInfo
    {
        get
        {
            using var lease = Acquire();
            return ModelInfo.FromSnapshot(lease.Snapshot);
        }
    }

    public BrainLease Acquire()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BrainStore));
        }

        while (true)
        {
            var holder = Volatile.Read(ref _current);
            holder.AddRef();
            if (Volatile.Read(ref _disposed) != 0)
            {
                holder.Release();
                throw new ObjectDisposedException(nameof(BrainStore));
            }
            if (ReferenceEquals(holder, Volatile.Read(ref _current)))
            {
                return new BrainLease(holder);
            }
            holder.Release();
        }
    }

    public async Task<ModelInfo> HotSwapAsync(
        string newModelPath,
        CancellationToken cancellationToken = default,
        string? sha256 = null)
    {
        if (string.IsNullOrWhiteSpace(newModelPath))
        {
            throw new ArgumentException("A new model path is required.", nameof(newModelPath));
        }

        await _swapLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(BrainStore));
            }

            var snapshot = await Task.Run(
                () => BrainSnapshot.Load(newModelPath), cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                snapshot.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (!string.IsNullOrWhiteSpace(sha256))
            {
                snapshot.Meta.Sha256 = sha256;
            }
            var replacement = new SnapshotHolder(snapshot);
            var previous = Interlocked.Exchange(ref _current, replacement);
            previous.Retire();
            return ModelInfo.FromSnapshot(snapshot);
        }
        finally
        {
            _swapLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _current.Retire();
        // Keep the swap semaphore alive: an in-flight updater may still release it.
    }
}

internal sealed class SnapshotHolder
{
    private int _references;
    private int _retired;
    private int _disposed;

    public BrainSnapshot Snapshot { get; }

    public SnapshotHolder(BrainSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public void AddRef() => Interlocked.Increment(ref _references);

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0 && Volatile.Read(ref _retired) != 0)
        {
            DisposeSnapshot();
        }
    }

    public void Retire()
    {
        Volatile.Write(ref _retired, 1);
        if (Volatile.Read(ref _references) == 0)
        {
            DisposeSnapshot();
        }
    }

    private void DisposeSnapshot()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Snapshot.Dispose();
        }
    }
}

public sealed class BrainLease : IDisposable
{
    private SnapshotHolder? _holder;

    internal BrainLease(SnapshotHolder holder)
    {
        _holder = holder;
    }

    public BrainSnapshot Snapshot => _holder?.Snapshot
        ?? throw new ObjectDisposedException(nameof(BrainLease));

    public void Dispose() => Interlocked.Exchange(ref _holder, null)?.Release();
}
