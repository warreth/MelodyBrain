using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class PersonalRerankerTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ListeningHistoryService _history;
    private readonly PersonalReranker _reranker;

    public PersonalRerankerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-rerank-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _history = new ListeningHistoryService(
            _config, _store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance);
        _reranker = new PersonalReranker(
            _history, _config, NullLogger<PersonalReranker>.Instance);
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
    public void RepeatedSkipsSuppressMoreThanASingleSkip()
    {
        AddCompleted(94, 6);
        AddSkip(64, 1);
        AddSkip(3, 3);
        using var lease = _store.Acquire();
        var candidates = Candidates(lease.Snapshot, [94, 64, 3]);
        var results = _reranker.Rerank(
            lease.Snapshot,
            candidates,
            new RerankRequest
            {
                Limit = 3,
                UsePersonalization = true,
                FamiliarityMix = 0,
            }).ToDictionary(item => item.Track.TrackId);

        Assert.True(results[64].Score < results[94].Score);
        Assert.True(results[3].Score < results[64].Score);
        Assert.Equal("Skipped before", results[3].Reason);
    }

    [Fact]
    public void LessLikeFeedbackIsStronglySuppressed()
    {
        AddCompleted(94, 10);
        _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = 3,
            Action = FeedbackActions.LessLike,
        });
        using var lease = _store.Acquire();
        var results = _reranker.Rerank(
            lease.Snapshot,
            Candidates(lease.Snapshot, [94, 3]),
            new RerankRequest
            {
                Limit = 2,
                UsePersonalization = true,
                FamiliarityMix = 0,
            }).ToDictionary(item => item.Track.TrackId);

        Assert.True(!results.ContainsKey(3) || results[3].Score < results[94].Score);
        if (results.TryGetValue(3, out var disliked))
        {
            Assert.Equal("Less like this", disliked.Reason);
        }
    }

    [Fact]
    public void LessLikeFeedbackWorksWithoutALongHistory()
    {
        _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = 3,
            Action = FeedbackActions.ThumbsDown,
        });
        using var lease = _store.Acquire();
        var results = _reranker.Rerank(
            lease.Snapshot,
            Candidates(lease.Snapshot, [94, 3]),
            new RerankRequest
            {
                Limit = 2,
                UsePersonalization = true,
                FamiliarityMix = 0,
            }).ToDictionary(item => item.Track.TrackId);

        Assert.True(!results.ContainsKey(3) || results[3].Score < results[94].Score);
        if (results.TryGetValue(3, out var disliked))
        {
            Assert.Equal("Less like this", disliked.Reason);
        }
    }

    [Fact]
    public void RecencyDecayPrefersTheRecentTrack()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var now = DateTimeOffset.UtcNow;
        AddCompleted(94, 1, now.AddDays(-1));
        AddCompleted(64, 1, now.AddDays(-90));
        var profile = _history.BuildTasteProfile(snapshot, now);
        Assert.True(profile.TrackWeights[94] > profile.TrackWeights[64]);
    }

    [Fact]
    public void FamiliarityMixProducesTheRequestedKnownShare()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var tracks = snapshot.GetPopularTracks(20).Select(track => track.TrackId).ToArray();
        var candidates = tracks.Select((id, index) => new RerankCandidate(
            snapshot.GetTrack(id)!,
            snapshot.GetTrackVector(id),
            0.5,
            index < 10,
            "radio")).ToList();
        var results = _reranker.Rerank(
            snapshot,
            candidates,
            new RerankRequest
            {
                Limit = 10,
                FamiliarityMix = 60,
                UsePersonalization = false,
            });

        var firstTen = results.Take(10).ToList();
        Assert.True(results.Count > 10);
        Assert.Equal(10, firstTen.Count);
        Assert.Equal(6, firstTen.Count(item => item.IsKnown));
        Assert.Equal(4, firstTen.Count(item => !item.IsKnown));
    }

    [Fact]
    public void CurrentTimeSlotAddsASubtleBoost()
    {
        var now = DateTimeOffset.UtcNow;
        AddCompleted(94, 10, now);
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var results = _reranker.Rerank(
            snapshot,
            Candidates(snapshot, [94, 14]),
            new RerankRequest
            {
                Limit = 2,
                FamiliarityMix = 0,
                UsePersonalization = true,
                TimeOfDayAwareness = true,
                Now = now,
            }).ToDictionary(item => item.Track.TrackId);

        Assert.True(results[94].Score >= results[14].Score);
        Assert.Contains("mood", results[94].Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TimeOfDaySettingDisablesTheSlotBoost()
    {
        var settings = _config.GetSettings();
        settings.TimeOfDayAwareness = false;
        _config.SaveSettings(settings);
        var now = DateTimeOffset.UtcNow;
        AddCompleted(94, 10, now);
        using var lease = _store.Acquire();
        var results = _reranker.Rerank(
            lease.Snapshot,
            Candidates(lease.Snapshot, [94, 14]),
            new RerankRequest
            {
                Limit = 2,
                FamiliarityMix = 0,
                UsePersonalization = true,
                TimeOfDayAwareness = true,
                Now = now,
            });

        Assert.DoesNotContain(
            results,
            item => item.Reason.Contains("mood", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ArtistDiversityUsesTheNormalizedPrimaryName()
    {
        Assert.Equal("daft punk", TextNormalizer.PrimaryArtistKey("Daft Punk feat. Pharrell"));
        Assert.Equal("daft punk", TextNormalizer.PrimaryArtistKey("Daft Punk, Pharrell Williams & Nile Rodgers"));
    }

    [Fact]
    public void LessLikeFeedbackSuppressesOnlyThatTrackAndNotOtherTracksBySameArtist()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var pair = snapshot.GetPopularTracks(200)
            .GroupBy(t => t.ArtistId)
            .First(g => g.Count() >= 2)
            .Take(2)
            .ToList();
        var disliked = pair[0];
        var sameArtistOther = pair[1];
        var neutral = snapshot.GetPopularTracks(200).First(t => t.ArtistId != disliked.ArtistId);

        AddCompleted(neutral.TrackId, 10);
        _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = disliked.TrackId,
            Action = FeedbackActions.LessLike,
        });

        var profile = _history.BuildTasteProfile(snapshot, DateTimeOffset.UtcNow);
        Assert.Contains(disliked.TrackId, profile.LessLikeTracks);
        Assert.DoesNotContain(disliked.ArtistId, profile.MutedArtists);

        var results = _reranker.Rerank(
            snapshot,
            Candidates(snapshot, [neutral.TrackId, disliked.TrackId, sameArtistOther.TrackId]),
            new RerankRequest
            {
                Limit = 3,
                UsePersonalization = true,
                FamiliarityMix = 0,
            });

        Assert.DoesNotContain(results, item => item.Track.TrackId == disliked.TrackId);
        Assert.Contains(results, item => item.Track.TrackId == sameArtistOther.TrackId);

        _history.RecordFeedback(new FeedbackRequest
        {
            ArtistId = disliked.ArtistId,
            Action = FeedbackActions.ArtistMute,
        });
        var mutedResults = _reranker.Rerank(
            snapshot,
            Candidates(snapshot, [neutral.TrackId, disliked.TrackId, sameArtistOther.TrackId]),
            new RerankRequest
            {
                Limit = 3,
                UsePersonalization = true,
                FamiliarityMix = 0,
            });

        Assert.DoesNotContain(mutedResults, item => item.Track.ArtistId == disliked.ArtistId);
        Assert.Contains(mutedResults, item => item.Track.TrackId == neutral.TrackId);
    }

    [Fact]
    public void NegativeVectorPointsTowardDislikedTracksAndPenalizesSimilarCandidates()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var popular = snapshot.GetPopularTracks(20).ToList();
        var disliked = popular[0];
        var anchor = popular[1];
        AddCompleted(anchor.TrackId, 10);

        var dislikedVec = snapshot.GetTrackVector(disliked.TrackId)!;
        var syntheticDislikedNeighbor = popular[2] with
        {
            TrackId = 9_999_001,
            ArtistId = 9_999_001,
            ArtistName = "Synthetic Test A",
            Title = "Aligned Negative Neighbor",
        };

        var beforeResults = _reranker.Rerank(
            snapshot,
            [new RerankCandidate(syntheticDislikedNeighbor, dislikedVec, 0.70, false, "radio")],
            new RerankRequest
            {
                Limit = 1,
                UsePersonalization = true,
                FamiliarityMix = 0,
            }).ToDictionary(item => item.Track.TrackId);
        var beforeItem = beforeResults[9_999_001];

        _history.RecordFeedback(new FeedbackRequest
        {
            TrackId = disliked.TrackId,
            Action = FeedbackActions.LessLike,
        });

        var profile = _history.BuildTasteProfile(snapshot, DateTimeOffset.UtcNow);
        Assert.NotNull(profile.NegativeVector);

        double dot = 0;
        double norm = 0;
        for (var i = 0; i < profile.NegativeVector!.Length; i++)
        {
            dot += profile.NegativeVector[i] * (dislikedVec[i] / 127.0);
            norm += (dislikedVec[i] / 127.0) * (dislikedVec[i] / 127.0);
        }
        var cos = dot / Math.Sqrt(norm);
        Assert.True(cos > 0.5, $"Expected NegativeVector to align positively with disliked track, got cosine={cos:F4}");

        var afterResults = _reranker.Rerank(
            snapshot,
            [new RerankCandidate(syntheticDislikedNeighbor, dislikedVec, 0.70, false, "radio")],
            new RerankRequest
            {
                Limit = 1,
                UsePersonalization = true,
                FamiliarityMix = 0,
            }).ToDictionary(item => item.Track.TrackId);
        var afterItem = afterResults[9_999_001];

        Assert.True(
            afterItem.RawScore < beforeItem.RawScore - 0.20,
            $"Expected NegativeVector raw penalty >= 0.20 (before={beforeItem.RawScore:F4}, after={afterItem.RawScore:F4})");
        Assert.True(
            afterItem.Score < beforeItem.Score,
            $"Expected NegativeVector to penalize aligned candidate (before={beforeItem.Score:F4}, after={afterItem.Score:F4})");
    }

    private void AddCompleted(long trackId, int count, DateTimeOffset? at = null)
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId)!;
        var now = at ?? DateTimeOffset.UtcNow;
        for (var index = 0; index < count; index++)
        {
            _config.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = trackId,
                Artist = track.ArtistName,
                Title = track.Title,
                StartedAt = now.AddMinutes(-index * 10),
                EndedAt = now.AddMinutes(-index * 10).AddMinutes(3),
                ListenedSeconds = 200,
                DurationSeconds = 220,
                CompletionRatio = 0.9,
                EventType = ListeningEventTypes.Completed,
                HourOfDay = now.ToLocalTime().Hour,
                DayOfWeek = (int)now.ToLocalTime().DayOfWeek,
                Source = "session_live",
            });
        }
    }

    private void AddSkip(long trackId, int count)
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId)!;
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < count; index++)
        {
            _config.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = trackId,
                Artist = track.ArtistName,
                Title = track.Title,
                StartedAt = now.AddHours(-index - 1),
                EndedAt = now.AddHours(-index - 1).AddSeconds(15),
                ListenedSeconds = 15,
                DurationSeconds = 300,
                CompletionRatio = 0.05,
                EventType = ListeningEventTypes.EarlySkip,
                HourOfDay = now.ToLocalTime().Hour,
                DayOfWeek = (int)now.ToLocalTime().DayOfWeek,
                Source = "session_live",
            });
        }
    }

    [Fact]
    public void FamiliarityMix_FiftyPercent_InterleavesAndBalancesPools()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var tracks = snapshot.GetPopularTracks(40).Select(track => track.TrackId).ToArray();
        var candidates = tracks.Select((id, index) => new RerankCandidate(
            snapshot.GetTrack(id)!,
            snapshot.GetTrackVector(id),
            0.85 - index * 0.005,
            index % 2 == 0,
            "radio")).ToList();

        var zero = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest { Limit = 20, FamiliarityMix = 0, UsePersonalization = false, LibrarySynced = true });
        Assert.Equal(20, zero.Items.Take(20).Count());
        Assert.Equal(0, zero.Items.Take(20).Count(i => i.InLibrary));

        var hundred = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest { Limit = 20, FamiliarityMix = 100, UsePersonalization = false, LibrarySynced = true });
        Assert.Equal(20, hundred.Items.Take(20).Count());
        Assert.Equal(20, hundred.Items.Take(20).Count(i => i.InLibrary));

        var fifty = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest { Limit = 20, FamiliarityMix = 50, UsePersonalization = false, LibrarySynced = true });
        var firstTwenty = fifty.Items.Take(20).ToList();
        Assert.Equal(10, firstTwenty.Count(i => i.InLibrary));
        Assert.Equal(10, firstTwenty.Count(i => !i.InLibrary));
        Assert.Equal(10, fifty.MixInfo.InLibraryCount);
        Assert.Equal(10, fifty.MixInfo.DiscoveryCount);
        Assert.Null(fifty.MixInfo.MixNote);

        // Verify interleaved (not all 10 library tracks front-loaded).
        Assert.Contains(firstTwenty.Take(4), i => !i.InLibrary);
        Assert.Contains(firstTwenty.Take(4), i => i.InLibrary);
    }

    [Fact]
    public void FamiliarityMix_ShortLibrary_FillsRemainingAndSetsMixNote_AndRespectsRelevanceFloor()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var tracks = snapshot.GetPopularTracks(25).Select(track => track.TrackId).ToArray();
        var candidates = tracks.Select((id, index) => new RerankCandidate(
            snapshot.GetTrack(id)!,
            snapshot.GetTrackVector(id),
            index < 3 ? 0.85 : (index < 20 ? 0.70 : 0.05),
            index < 3 || index >= 20,
            "radio")).ToList();

        var outcome = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest { Limit = 10, FamiliarityMix = 50, UsePersonalization = false, LibrarySynced = true });

        var firstTen = outcome.Items.Take(10).ToList();
        Assert.Equal(3, firstTen.Count(i => i.InLibrary));
        Assert.Equal(7, firstTen.Count(i => !i.InLibrary));
        Assert.DoesNotContain(firstTen, i => i.RawScore < 0.2);
        Assert.NotNull(outcome.MixInfo.MixNote);
        Assert.Contains("Library has 3 matching tracks", outcome.MixInfo.MixNote!);

        var noLib = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest { Limit = 10, FamiliarityMix = 50, UsePersonalization = false, LibrarySynced = false });
        Assert.Equal(0, noLib.MixInfo.InLibraryCount);
        Assert.Equal(10, noLib.MixInfo.DiscoveryCount);
        Assert.Contains("No library synced yet", noLib.MixInfo.MixNote!);
    }

    [Fact]
    public void FamiliarityMix_BaseScoreFloor_RejectsUnrelatedLowSimilarityTracks_AndSlotZeroFavorsStrongest()
    {
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var tracks = snapshot.GetPopularTracks(16).Select(track => track.TrackId).ToArray();

        // Give played favorites strong BaseScore (0.80) and unplayed candidates very low BaseScore (0.12).
        var candidates = tracks.Select((id, index) => new RerankCandidate(
            snapshot.GetTrack(id)!,
            snapshot.GetTrackVector(id),
            index < 8 ? 0.80 : 0.12,
            true,
            "radio")).ToList();

        foreach (var id in tracks.Take(8))
        {
            AddCompleted(id, 4);
        }

        var outcome = _reranker.RerankWithMetadata(
            snapshot,
            candidates,
            new RerankRequest
            {
                Limit = 6,
                FamiliarityMix = 50,
                UsePersonalization = true,
                LibraryOnly = true,
                LibrarySynced = true,
                AllowRecent = true,
            });

        var topSix = outcome.Items.Take(6).ToList();
        Assert.All(topSix, item => Assert.True(item.BaseScore >= 0.55));
        Assert.True(topSix[0].IsPlayedOrLiked);
    }

    private static List<RerankCandidate> Candidates(
        BrainSnapshot snapshot,
        IReadOnlyList<long> ids) =>
        ids.Select(id =>
        {
            var track = snapshot.GetTrack(id)!;
            return new RerankCandidate(
                track,
                snapshot.GetTrackVector(id),
                0.5,
                false,
                "radio");
        }).ToList();
}
