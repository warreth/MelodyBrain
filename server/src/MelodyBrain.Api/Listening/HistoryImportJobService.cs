using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.Api.Listening;

public sealed class HistoryImportJobService : IDisposable
{
    private static readonly Regex UsernamePattern = new(
        "^[A-Za-z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ListenBrainzHistoryImporter _importer;
    private readonly ILogger<HistoryImportJobService> _logger;
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private HistoryImportStatus _status = new()
    {
        State = "idle",
        Message = "No import running.",
    };

    public HistoryImportJobService(
        ListenBrainzHistoryImporter importer,
        ILogger<HistoryImportJobService> logger)
    {
        _importer = importer;
        _logger = logger;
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
        out string? error)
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
            if (_status.State == "running")
            {
                status = _status;
                statusCode = StatusCodes.Status409Conflict;
                error = "A history import is already running.";
                return false;
            }

            _activeCts?.Dispose();
            var cts = new CancellationTokenSource();
            _activeCts = cts;
            var startedAt = DateTimeOffset.UtcNow;
            _status = new HistoryImportStatus
            {
                State = "running",
                Source = "listenbrainz",
                Username = user,
                Message = $"Connecting to ListenBrainz for {user}...",
                StartedAt = startedAt,
            };
            status = _status;
            statusCode = StatusCodes.Status202Accepted;
            error = null;

            _activeTask = Task.Run(() => RunListenBrainzAsync(user, token, incremental, maxListens, startedAt, cts));
            return true;
        }
    }

    public HistoryImportStatus Cancel()
    {
        lock (_gate)
        {
            if (_status.State == "running" && _activeCts is not null)
            {
                _activeCts.Cancel();
                _status = new HistoryImportStatus
                {
                    State = "cancelled",
                    Source = _status.Source,
                    Username = _status.Username,
                    Imported = _status.Imported,
                    Matched = _status.Matched,
                    Skipped = _status.Skipped,
                    PagesFetched = _status.PagesFetched,
                    OldestDate = _status.OldestDate,
                    NewestDate = _status.NewestDate,
                    Message = $"Import cancelled after {_status.Imported} imported plays.",
                    StartedAt = _status.StartedAt,
                    FinishedAt = DateTimeOffset.UtcNow,
                };
            }
            return _status;
        }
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
                progress =>
                {
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_activeCts, cts) || _status.State != "running")
                        {
                            return;
                        }
                        _status = new HistoryImportStatus
                        {
                            State = "running",
                            Source = "listenbrainz",
                            Username = user,
                            Imported = progress.Imported,
                            Matched = progress.Matched,
                            Skipped = progress.Skipped,
                            PagesFetched = progress.PagesFetched,
                            OldestDate = progress.OldestDate,
                            NewestDate = progress.NewestDate,
                            Message = progress.Message,
                            StartedAt = startedAt,
                        };
                    }
                },
                cts.Token);

            lock (_gate)
            {
                if (!ReferenceEquals(_activeCts, cts))
                {
                    return;
                }
                _status = new HistoryImportStatus
                {
                    State = result.Cancelled ? "cancelled" : (result.Ok ? "completed" : "failed"),
                    Source = "listenbrainz",
                    Username = user,
                    Imported = result.Imported,
                    Matched = result.Matched,
                    Skipped = result.Skipped,
                    PagesFetched = result.PagesFetched,
                    OldestDate = result.OldestDate,
                    NewestDate = result.NewestDate,
                    Message = result.Message,
                    StartedAt = startedAt,
                    FinishedAt = DateTimeOffset.UtcNow,
                };
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _status = new HistoryImportStatus
                    {
                        State = "cancelled",
                        Source = "listenbrainz",
                        Username = user,
                        Imported = _status.Imported,
                        Matched = _status.Matched,
                        Skipped = _status.Skipped,
                        PagesFetched = _status.PagesFetched,
                        OldestDate = _status.OldestDate,
                        NewestDate = _status.NewestDate,
                        Message = $"Import cancelled after {_status.Imported} imported plays.",
                        StartedAt = startedAt,
                        FinishedAt = DateTimeOffset.UtcNow,
                    };
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Background ListenBrainz import failed for {User}", user);
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _status = new HistoryImportStatus
                    {
                        State = "failed",
                        Source = "listenbrainz",
                        Username = user,
                        Imported = _status.Imported,
                        Matched = _status.Matched,
                        Skipped = _status.Skipped,
                        PagesFetched = _status.PagesFetched,
                        OldestDate = _status.OldestDate,
                        NewestDate = _status.NewestDate,
                        Message = exception.Message,
                        StartedAt = startedAt,
                        FinishedAt = DateTimeOffset.UtcNow,
                    };
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                _activeCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }
}
