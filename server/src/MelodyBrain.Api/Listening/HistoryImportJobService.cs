using System.Text.RegularExpressions;
using MelodyBrain.Api.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.Api.Listening;

public sealed class HistoryImportJobService : IDisposable
{
    private static readonly Regex UsernamePattern = new(
        "^[A-Za-z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ListenBrainzHistoryImporter _importer;
    private readonly AppConfigStore? _config;
    private readonly ILogger<HistoryImportJobService> _logger;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);
    private HistoryImportStatus _status;
    private DateTimeOffset _lastRunningPersistUtc = DateTimeOffset.MinValue;

    public HistoryImportJobService(
        ListenBrainzHistoryImporter importer,
        ILogger<HistoryImportJobService> logger,
        AppConfigStore? config = null)
    {
        _importer = importer;
        _logger = logger;
        _config = config;
        _status = _config?.GetListenBrainzLastStatus() ?? new HistoryImportStatus
        {
            State = "idle",
            Message = "No import running.",
        };
        if (_status.State is "running" or "paused")
        {
            _status = BuildStatus(
                _status,
                state: "cancelled",
                message: "Previous import was interrupted by a restart.",
                finishedAt: DateTimeOffset.UtcNow);
        }
    }

    public HistoryImportStatus GetStatus()
    {
        lock (_gate)
        {
            return _status;
        }
    }

    public bool TryStartListenBrainzImport(
        string username,
        string? token,
        bool incremental,
        int maxListens,
        out HistoryImportStatus status,
        out int statusCode,
        out string? error,
        bool saveCredentials = false)
    {
        var user = (username ?? string.Empty).Trim();
        if (!UsernamePattern.IsMatch(user))
        {
            status = GetStatus();
            statusCode = StatusCodes.Status400BadRequest;
            error = "ListenBrainz username must be 1 to 64 letters, numbers, underscores or hyphens.";
            return false;
        }

        lock (_gate)
        {
            if (_status.State is "running" or "paused" || _activeTask is { IsCompleted: false })
            {
                status = _status;
                statusCode = StatusCodes.Status409Conflict;
                error = _status.State is "running" or "paused"
                    ? "A history import is already running."
                    : "The previous import is still stopping. Try again in a moment.";
                return false;
            }

            if (saveCredentials && _config is not null)
            {
                var settings = _config.GetSettings();
                settings.ListenBrainzUsername = user;
                if (!string.IsNullOrWhiteSpace(token))
                {
                    settings.ListenBrainzToken = ListenBrainzHistoryImporter.NormalizeToken(token);
                }
                settings.ListenBrainzIncremental = true;
                if (settings.ListenBrainzSyncIntervalHours <= 0)
                {
                    settings.ListenBrainzSyncIntervalHours = 24;
                }
                settings.ListenBrainzAutoSyncEnabled = true;
                _config.SaveSettings(settings);
            }

            _activeCts?.Dispose();
            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _pauseGate.Set();
            var startedAt = DateTimeOffset.UtcNow;
            var resolvedToken = string.IsNullOrWhiteSpace(token)
                ? _config?.GetSettings().ListenBrainzToken
                : token;
            _status = new HistoryImportStatus
            {
                State = "running",
                Source = "listenbrainz",
                Username = user,
                Message = $"Connecting to ListenBrainz for {user}...",
                StartedAt = startedAt,
            };
            _lastRunningPersistUtc = DateTimeOffset.UtcNow;
            PersistStatusSafe(_status, markSynced: false);
            status = _status;
            statusCode = StatusCodes.Status202Accepted;
            error = null;

            _activeTask = Task.Run(() => RunListenBrainzAsync(user, resolvedToken, incremental, maxListens, startedAt, cts));
            return true;
        }
    }

    public bool TryStartFileImport(
        string tempFilePath,
        string originalFileName,
        out HistoryImportStatus status,
        out int statusCode,
        out string? error)
    {
        var safeName = string.IsNullOrWhiteSpace(originalFileName)
            ? "history-archive"
            : Path.GetFileName(originalFileName);
        lock (_gate)
        {
            if (_status.State is "running" or "paused" || _activeTask is { IsCompleted: false })
            {
                status = _status;
                statusCode = StatusCodes.Status409Conflict;
                error = _status.State is "running" or "paused"
                    ? "A history import is already running."
                    : "The previous import is still stopping. Try again in a moment.";
                return false;
            }

            _activeCts?.Dispose();
            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _pauseGate.Set();
            var startedAt = DateTimeOffset.UtcNow;
            _status = new HistoryImportStatus
            {
                State = "running",
                Source = "upload",
                Username = safeName,
                Message = $"Importing {safeName} in the background...",
                StartedAt = startedAt,
            };
            _lastRunningPersistUtc = DateTimeOffset.UtcNow;
            PersistStatusSafe(_status, markSynced: false);
            status = _status;
            statusCode = StatusCodes.Status202Accepted;
            error = null;

            _activeTask = Task.Run(() => RunFileImportAsync(tempFilePath, safeName, startedAt, cts));
            return true;
        }
    }

    public HistoryImportStatus Pause()
    {
        lock (_gate)
        {
            if (_status.State == "running")
            {
                _pauseGate.Reset();
                _status = BuildStatus(_status, state: "paused", message: "Import paused.");
                PersistStatusSafe(_status, markSynced: false);
            }
            return _status;
        }
    }

    public HistoryImportStatus Resume()
    {
        lock (_gate)
        {
            if (_status.State == "paused")
            {
                _pauseGate.Set();
                _status = BuildStatus(_status, state: "running", message: "Resuming import...");
                PersistStatusSafe(_status, markSynced: false);
            }
            return _status;
        }
    }

    public HistoryImportStatus Cancel()
    {
        lock (_gate)
        {
            if (_status.State is "running" or "paused" && _activeCts is not null)
            {
                _pauseGate.Set();
                _activeCts.Cancel();
                _status = BuildStatus(
                    _status,
                    state: "cancelled",
                    message: $"Import cancelled after {_status.Imported} imported plays.",
                    finishedAt: DateTimeOffset.UtcNow);
                PersistStatusSafe(_status, markSynced: false);
            }
            return _status;
        }
    }

    private Task WaitIfPausedAsync(CancellationToken ct)
    {
        if (_pauseGate.IsSet)
        {
            return Task.CompletedTask;
        }
        return Task.Run(() => _pauseGate.Wait(ct), ct);
    }

    private async Task RunListenBrainzAsync(
        string user,
        string? token,
        bool incremental,
        int maxListens,
        DateTimeOffset startedAt,
        CancellationTokenSource cts)
    {
        try
        {
            var result = await _importer.ImportListenBrainzAsync(
                user,
                maxListens,
                token,
                incremental,
                progress => UpdateProgress(cts, "listenbrainz", user, startedAt, progress),
                cts.Token,
                WaitIfPausedAsync);
            FinishJob(cts, "listenbrainz", user, startedAt, result, markSyncedOnOk: true);
        }
        catch (OperationCanceledException)
        {
            FinishCancelled(cts, "listenbrainz", user, startedAt);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Background ListenBrainz import failed for {User}", user);
            FinishFailed(cts, "listenbrainz", user, startedAt, exception.Message);
        }
    }

    private async Task RunFileImportAsync(
        string tempFilePath,
        string safeName,
        DateTimeOffset startedAt,
        CancellationTokenSource cts)
    {
        try
        {
            await using var stream = new FileStream(
                tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var result = await _importer.ImportFileAsync(
                stream,
                safeName,
                cts.Token,
                onProgress: progress => UpdateProgress(cts, "upload", safeName, startedAt, progress),
                waitIfPaused: WaitIfPausedAsync);
            FinishJob(cts, "upload", safeName, startedAt, result, markSyncedOnOk: false);
        }
        catch (OperationCanceledException)
        {
            FinishCancelled(cts, "upload", safeName, startedAt);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Background history upload import failed for {File}", safeName);
            FinishFailed(cts, "upload", safeName, startedAt, exception.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFilePath))
                {
                    File.Delete(tempFilePath);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup of spooled upload file.
            }
        }
    }

    private void UpdateProgress(
        CancellationTokenSource cts,
        string source,
        string username,
        DateTimeOffset startedAt,
        HistoryImportProgress progress)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_activeCts, cts) || _status.State is not ("running" or "paused"))
            {
                return;
            }
            var state = _pauseGate.IsSet ? "running" : "paused";
            _status = new HistoryImportStatus
            {
                State = state,
                Source = source,
                Username = username,
                Imported = progress.Imported,
                AlreadyImported = progress.AlreadyImported,
                Matched = progress.Matched,
                Skipped = progress.Skipped,
                PagesFetched = progress.PagesFetched,
                TotalListens = progress.TotalListens,
                ProgressPercent = progress.ProgressPercent,
                OldestDate = progress.OldestDate,
                NewestDate = progress.NewestDate,
                Message = state == "paused" ? "Import paused." : progress.Message,
                StartedAt = startedAt,
            };
            var nowUtc = DateTimeOffset.UtcNow;
            if (nowUtc - _lastRunningPersistUtc >= TimeSpan.FromSeconds(3))
            {
                _lastRunningPersistUtc = nowUtc;
                PersistStatusSafe(_status, markSynced: false);
            }
        }
    }

    private void FinishJob(
        CancellationTokenSource cts,
        string source,
        string username,
        DateTimeOffset startedAt,
        HistoryImportResult result,
        bool markSyncedOnOk)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_activeCts, cts))
            {
                return;
            }
            _status = new HistoryImportStatus
            {
                State = result.Cancelled ? "cancelled" : (result.Ok ? "completed" : "failed"),
                Source = source,
                Username = username,
                Imported = result.Imported,
                AlreadyImported = result.AlreadyImported,
                Matched = result.Matched,
                Skipped = result.Skipped,
                PagesFetched = result.PagesFetched,
                TotalListens = result.TotalListens,
                ProgressPercent = result.Ok ? 100 : result.ProgressPercent,
                OldestDate = result.OldestDate,
                NewestDate = result.NewestDate,
                Message = result.Message,
                StartedAt = startedAt,
                FinishedAt = DateTimeOffset.UtcNow,
            };
            PersistStatusSafe(_status, markSynced: markSyncedOnOk && result.Ok && !result.Cancelled);
        }
    }

    private void FinishCancelled(CancellationTokenSource cts, string source, string username, DateTimeOffset startedAt)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _status = BuildStatus(
                    _status,
                    state: "cancelled",
                    source: source,
                    username: username,
                    message: $"Import cancelled after {_status.Imported} imported plays.",
                    startedAt: startedAt,
                    finishedAt: DateTimeOffset.UtcNow);
                PersistStatusSafe(_status, markSynced: false);
            }
        }
    }

    private void FinishFailed(CancellationTokenSource cts, string source, string username, DateTimeOffset startedAt, string message)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _status = BuildStatus(
                    _status,
                    state: "failed",
                    source: source,
                    username: username,
                    message: message,
                    startedAt: startedAt,
                    finishedAt: DateTimeOffset.UtcNow);
                PersistStatusSafe(_status, markSynced: false);
            }
        }
    }

    private static HistoryImportStatus BuildStatus(
        HistoryImportStatus current,
        string? state = null,
        string? source = null,
        string? username = null,
        string? message = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? finishedAt = null) => new()
    {
        State = state ?? current.State,
        Source = source ?? current.Source,
        Username = username ?? current.Username,
        Imported = current.Imported,
        AlreadyImported = current.AlreadyImported,
        Matched = current.Matched,
        Skipped = current.Skipped,
        PagesFetched = current.PagesFetched,
        TotalListens = current.TotalListens,
        ProgressPercent = current.ProgressPercent,
        OldestDate = current.OldestDate,
        NewestDate = current.NewestDate,
        Message = message ?? current.Message,
        StartedAt = startedAt ?? current.StartedAt,
        FinishedAt = finishedAt ?? current.FinishedAt,
    };

    private void PersistStatusSafe(HistoryImportStatus status, bool markSynced)
    {
        if (_config is null) return;
        try
        {
            _config.SaveListenBrainzLastStatus(status);
            if (markSynced)
            {
                var settings = _config.GetSettings();
                settings.ListenBrainzLastSyncedAt = status.FinishedAt ?? DateTimeOffset.UtcNow;
                _config.SaveSettings(settings);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist ListenBrainz import status");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _pauseGate.Set();
            try
            {
                _activeCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _activeCts?.Dispose();
            _activeCts = null;
            _pauseGate.Dispose();
        }
    }
}
