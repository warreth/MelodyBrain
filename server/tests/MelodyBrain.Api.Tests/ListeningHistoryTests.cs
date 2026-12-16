using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class ListeningClassifierTests
{
    [Fact]
    public void MicroTapsAndPausesAreIgnored()
    {
        Assert.Null(ListeningEventClassifier.Classify(2, 300, true, false));
        Assert.Null(ListeningEventClassifier.Classify(60, 300, false, true));
    }

    [Fact]
    public void ClassifiesEarlyMidAndCompleted()
    {
        Assert.Equal(
            ListeningEventTypes.EarlySkip,
            ListeningEventClassifier.Classify(10, 300, true, false));
        Assert.Equal(
            ListeningEventTypes.MidSkip,
            ListeningEventClassifier.Classify(120, 300, true, false));
        Assert.Equal(
            ListeningEventTypes.Completed,
            ListeningEventClassifier.Classify(240, 300, true, false));
    }

    [Fact]
    public void NearTheEndCountsAsCompleted()
    {
        Assert.Equal(
            ListeningEventTypes.Completed,
            ListeningEventClassifier.Classify(12, 20, true, false));
    }

    [Fact]
    public void DayPartBucketsAreStable()
    {
        Assert.Equal("morning", ListeningEventClassifier.DayPart(8));
        Assert.Equal("afternoon", ListeningEventClassifier.DayPart(14));
        Assert.Equal("evening", ListeningEventClassifier.DayPart(20));
        Assert.Equal("night", ListeningEventClassifier.DayPart(2));
    }
}

public sealed class ListeningHistoryTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ListeningHistoryService _history;

    public ListeningHistoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-history-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _history = new ListeningHistoryService(
            _config,
            _store,
            new TrackResolver(),
            NullLogger<ListeningHistoryService>.Instance);
    }

    public void Dispose()
    {
        _store.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SyncedPlaysAreDeduplicatedWithinTheWindow()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var playedAt = DateTimeOffset.UtcNow.AddHours(-2);
        Assert.True(_history.RecordSyncedPlay(
            "user", "srv-94", track, track.ArtistName, track.Title,
            playedAt, 320, 300));
        Assert.False(_history.RecordSyncedPlay(
            "user", "srv-94", track, track.ArtistName, track.Title,
            playedAt.AddSeconds(20), 320, 300));
        Assert.Single(_config.ListListeningEvents(10));
    }

    [Fact]
    public void TasteProfileBuildsWeightsSkipsAndNegativeFeedback()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var track = snapshot.GetTrack(94)!;
        var skipped = snapshot.GetTrack(64)!;
        var disliked = snapshot.GetTrack(3)!;
        var now = DateTimeOffset.UtcNow;
        for (var day = 1; day <= 6; day++)
        {
            _config.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = track.TrackId,
                Artist = track.ArtistName,
                Title = track.Title,
                StartedAt = now.AddDays(-day),
                EndedAt = now.AddDays(-day).AddMinutes(3),
                ListenedSeconds = 180,
                DurationSeconds = 200,
                CompletionRatio = 0.9,
                EventType = ListeningEventTypes.Completed,
                HourOfDay = now.ToLocalTime().Hour,
                DayOfWeek = (int)now.ToLocalTime().DayOfWeek,
                Source = "session_live",
            });
        }
        for (var index = 0; index < 3; index++)
        {
            _config.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = skipped.TrackId,
                Artist = skipped.ArtistName,
                Title = skipped.Title,
                StartedAt = now.AddHours(-index - 1),
                EndedAt = now.AddHours(-index - 1).AddSeconds(12),
                ListenedSeconds = 12,
                DurationSeconds = 300,
                CompletionRatio = 0.04,
                EventType = ListeningEventTypes.EarlySkip,
                HourOfDay = now.ToLocalTime().Hour,
                DayOfWeek = (int)now.ToLocalTime().DayOfWeek,
                Source = "session_live",
            });
        }
        var feedback = _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = disliked.TrackId,
            Action = FeedbackActions.LessLike,
        });
        Assert.NotNull(feedback);
        Assert.Equal(disliked.Title, feedback!.Title);

        var profile = _history.BuildTasteProfile(snapshot, now);
        Assert.True(profile.TrackWeights[track.TrackId] > 0);
        Assert.Equal(3, profile.TrackSkips[skipped.TrackId]);
        Assert.Contains(disliked.TrackId, profile.LessLikeTracks);
        Assert.True(profile.NegativeVector is { Length: > 0 });
        Assert.True(profile.HasEnoughHistory);
    }

    [Fact]
    public void TasteSummaryContainsCountsAndFeedback()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        _config.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = track.TrackId,
            Artist = track.ArtistName,
            Title = track.Title,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-20),
            ListenedSeconds = 180,
            DurationSeconds = 200,
            CompletionRatio = 0.9,
            EventType = ListeningEventTypes.Completed,
            HourOfDay = 20,
            DayOfWeek = 5,
            Source = "session_live",
        });
        _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = track.TrackId,
            Action = FeedbackActions.LessLike,
        });

        var summary = _history.GetTasteSummary(lease.Snapshot);
        Assert.Equal(1, summary.TotalEvents);
        Assert.Equal(1, summary.Completed);
        Assert.Single(summary.LessLike);
        Assert.Contains(summary.TopArtists, item => item.Name == track.ArtistName);
    }

    [Fact]
    public void TasteSummaryCountsBeyondTheRecentWindow()
    {
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 1001; index++)
        {
            _config.AddListeningEvent(new ListeningEventRecord
            {
                Artist = "Loop",
                Title = $"Track {index}",
                StartedAt = now.AddSeconds(-index),
                ListenedSeconds = 10,
                DurationSeconds = 240,
                CompletionRatio = 0.04,
                EventType = ListeningEventTypes.EarlySkip,
                HourOfDay = 20,
                DayOfWeek = 5,
                Source = "session_live",
            });
        }

        using var lease = _store.Acquire();
        var summary = _history.GetTasteSummary(lease.Snapshot);

        Assert.Equal(1001, summary.TotalEvents);
        Assert.Equal(1001, summary.EarlySkips);
    }

    [Fact]
    public void FavoritesDoNotHideUserFeedbackFromTheTasteProfile()
    {
        var now = DateTimeOffset.UtcNow;
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var favorites = Enumerable.Range(0, 401)
            .Select(id =>
            {
                var track = snapshot.GetTrack(id)!;
                return new TrackFeedbackRecord
                {
                    TrackId = track.TrackId,
                    ArtistId = track.ArtistId,
                    RecordingMbid = track.RecordingMbid,
                    Action = FeedbackActions.Liked,
                    Source = FeedbackSources.Favorite,
                    CreatedAt = now,
                };
            })
            .ToList();
        _config.ReplaceFavoriteFeedback(favorites);
        var disliked = snapshot.GetTrack(401)!;
        _config.AddFeedback(new TrackFeedbackRecord
        {
            TrackId = disliked.TrackId,
            ArtistId = disliked.ArtistId,
            RecordingMbid = disliked.RecordingMbid,
            Action = FeedbackActions.LessLike,
            Source = FeedbackSources.User,
            CreatedAt = now.AddDays(-1),
        });

        var profile = _history.BuildTasteProfile(snapshot, now);
        var summary = _history.GetTasteSummary(snapshot);

        Assert.Contains(disliked.TrackId, profile.LessLikeTracks);
        Assert.Contains(summary.LessLike, item => item.TrackId == disliked.TrackId);
    }

    [Fact]
    public void PruningAggregatesOldPlaysAndSkips()
    {
        var now = DateTimeOffset.UtcNow;
        _config.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = 94,
            Artist = "Daft Punk",
            Title = "One More Time",
            StartedAt = now.AddDays(-200),
            EndedAt = now.AddDays(-200).AddMinutes(3),
            ListenedSeconds = 200,
            DurationSeconds = 320,
            CompletionRatio = 0.625,
            EventType = ListeningEventTypes.Completed,
            Source = "session_live",
        });
        _config.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = 94,
            Artist = "Daft Punk",
            Title = "One More Time",
            StartedAt = now.AddDays(-190),
            EndedAt = now.AddDays(-190).AddSeconds(10),
            ListenedSeconds = 10,
            DurationSeconds = 320,
            CompletionRatio = 0.03,
            EventType = ListeningEventTypes.EarlySkip,
            Source = "session_live",
        });
        _config.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = 94,
            Artist = "Daft Punk",
            Title = "One More Time",
            StartedAt = now.AddHours(-1),
            EndedAt = now.AddHours(-1).AddMinutes(3),
            ListenedSeconds = 200,
            DurationSeconds = 320,
            CompletionRatio = 0.625,
            EventType = ListeningEventTypes.Completed,
            Source = "session_live",
        });

        Assert.Equal(2, _history.Prune());
        var aggregate = Assert.Single(_config.ListListeningAggregates(10));
        Assert.Equal(94, aggregate.TrackId);
        Assert.Equal(1, aggregate.CompletedCount);
        Assert.Equal(1, aggregate.SkipCount);

        using var lease = _store.Acquire();
        var profile = _history.BuildTasteProfile(lease.Snapshot, now);
        Assert.True(profile.TrackWeights[94] > 0);
    }

    [Fact]
    public void PruneRemovesOldEventsOnly()
    {
        _config.AddListeningEvent(new ListeningEventRecord
        {
            Artist = "Old",
            Title = "Old",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-200),
            EventType = ListeningEventTypes.Completed,
            Source = "session_live",
        });
        _config.AddListeningEvent(new ListeningEventRecord
        {
            Artist = "New",
            Title = "New",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            EventType = ListeningEventTypes.Completed,
            Source = "session_live",
        });

        Assert.Equal(1, _history.Prune());
        var remaining = _config.ListListeningEvents(10);
        Assert.Single(remaining);
        Assert.Equal("New", remaining[0].Artist);
    }

    [Fact]
    public void TasteSummaryPopulatesMutedArtistNameAndTopArtistId()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        _config.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = track.TrackId,
            Artist = track.ArtistName,
            Title = track.Title,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-15),
            ListenedSeconds = 200,
            DurationSeconds = 220,
            CompletionRatio = 0.9,
            EventType = ListeningEventTypes.Completed,
            HourOfDay = 19,
            DayOfWeek = 4,
            Source = "session_live",
        });

        var mute = _history.RecordFeedback(new FeedbackRequest
        {
            ArtistId = track.ArtistId,
            Action = FeedbackActions.ArtistMute,
        });
        Assert.NotNull(mute);

        var summary = _history.GetTasteSummary(lease.Snapshot);
        var muted = Assert.Single(summary.LessLike);
        Assert.Equal(FeedbackActions.ArtistMute, muted.Action);
        Assert.Equal(track.ArtistName, muted.ArtistName);
        var topArtist = Assert.Single(summary.TopArtists, a => a.Name == track.ArtistName);
        Assert.Equal(track.ArtistId, topArtist.ArtistId);
    }
}
