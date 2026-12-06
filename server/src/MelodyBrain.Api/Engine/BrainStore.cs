using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.Api.Engine;

/// <summary>
/// Read-only model store with reference-counted snapshots. Queries hold a lease
/// for their whole request; a hot-swap publishes a new snapshot atomically and
/// retires the old one only after the last in-flight lease is released.
/// </summary>
public sealed class BrainStore : IDisposable
{
    private readonly SemaphoreSlim _swapLock = new(1, 1);
    private readonly string _modelPath;
    private SnapshotHolder? _current;
    private int _disposed;

    public BrainStore(string modelPath, ILogger<BrainStore>? logger = null)
    {
        _modelPath = Path.GetFullPath(modelPath);
        if (TryLoad(_modelPath, logger, out var holder))
        {
            _current = holder;
            return;
        }
        logger?.LogWarning(
            "No model bundle is installed at {Path}. The API will start and wait for an install from the web UI.",
            _modelPath);
    }

    public bool HasModel => Volatile.Read(ref _current) is not null;

    public string InitialPath => _modelPath;

    public ModelInfo CurrentInfo
    {
        get
        {
            var holder = Volatile.Read(ref _current);
            if (holder is null)
            {
                return new ModelInfo(
                    "not installed", "none", 0, 0, 0, 0, null, null, _modelPath);
            }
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
            var holder = Volatile.Read(ref _current)
                         ?? throw new ModelNotInstalledException(_modelPath);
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
            previous?.Retire();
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
        Interlocked.Exchange(ref _current, null)?.Retire();
        // Keep the swap semaphore alive: an in-flight updater may still release it.
    }

    private static bool TryLoad(
        string path,
        ILogger<BrainStore>? logger,
        out SnapshotHolder? holder)
    {
        holder = null;
        if (!Directory.Exists(path))
        {
            return false;
        }
        if (!File.Exists(Path.Combine(path, "brain.sqlite"))
            || !File.Exists(Path.Combine(path, "vectors.usearch"))
            || !File.Exists(Path.Combine(path, "artists.usearch")))
        {
            return false;
        }
        try
        {
            holder = new SnapshotHolder(BrainSnapshot.Load(path));
            return true;
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Model bundle at {Path} could not be loaded", path);
            return false;
        }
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
        Interlocked.Exchange(ref _retired, 1);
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
