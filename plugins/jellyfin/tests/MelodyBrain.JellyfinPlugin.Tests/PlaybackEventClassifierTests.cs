using MelodyBrain.JellyfinPlugin.Services;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class PlaybackEventClassifierTests
{
    [Fact]
    public void ClassifiesEarlySkipMidSkipCompletedAndReplayedCorrectly()
    {
        var classifier = new PlaybackEventClassifier();
        var track = new TrackSnapshot("item1", "u1", "Daft Punk", "One More Time", "mbid-1", 320);
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Instant skip (<= 3s) returns null
        classifier.RecordStart("s0", track, t0);
        Assert.Null(classifier.CompleteAndClassify("s0", track, TimeSpan.FromSeconds(2).Ticks, false, "jf", t0.AddSeconds(2)));

        // Early skip (15s of 320s)
        classifier.RecordStart("s1", track, t0);
        classifier.RecordProgress("s1", TimeSpan.FromSeconds(15).Ticks);
        var early = classifier.CompleteAndClassify("s1", track, TimeSpan.FromSeconds(15).Ticks, false, "jf", t0.AddSeconds(15));
        Assert.NotNull(early);
        Assert.Equal("early_skip", early.EventType);
        Assert.Equal(15, early.ListenedSeconds);

        // Mid skip (65s of 320s ~20%, must not be early_skip)
        classifier.RecordStart("s1b", track, t0);
        var midEarly = classifier.CompleteAndClassify("s1b", track, TimeSpan.FromSeconds(65).Ticks, false, "jf", t0.AddSeconds(65));
        Assert.NotNull(midEarly);
        Assert.Equal("mid_skip", midEarly.EventType);

        // Mid skip (160s of 320s = 50%)
        classifier.RecordStart("s2", track, t0);
        var mid = classifier.CompleteAndClassify("s2", track, TimeSpan.FromSeconds(160).Ticks, false, "jf", t0.AddMinutes(3));
        Assert.NotNull(mid);
        Assert.Equal("mid_skip", mid.EventType);

        // Completed (>= 75%)
        classifier.RecordStart("s3", track, t0);
        var completed = classifier.CompleteAndClassify("s3", track, TimeSpan.FromSeconds(260).Ticks, false, "jf", t0.AddMinutes(5));
        Assert.NotNull(completed);
        Assert.Equal("completed", completed.EventType);

        // Replayed (same user + item completed within 30 min)
        classifier.RecordStart("s4", track, t0.AddMinutes(10));
        var replayed = classifier.CompleteAndClassify("s4", track, TimeSpan.FromSeconds(300).Ticks, true, "jf", t0.AddMinutes(15));
        Assert.NotNull(replayed);
        Assert.Equal("replayed", replayed.EventType);
    }

    [Fact]
    public void EvictsExpiredSessionsAndIgnoresMismatchedFallbackTrack()
    {
        var classifier = new PlaybackEventClassifier();
        var trackA = new TrackSnapshot("itemA", "u1", "Artist A", "Song A", null, 200);
        var trackB = new TrackSnapshot("itemB", "u1", "Artist B", "Song B", null, 220);
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Stale session > 6h is evicted when new session starts
        classifier.RecordStart("stale", trackA, t0);
        Assert.Equal(1, classifier.ActiveSessionCount);
        classifier.RecordStart("fresh", trackB, t0.AddHours(7));
        Assert.Equal(1, classifier.ActiveSessionCount);

        // If null-PlaySessionId key collides with a different track, prior state is ignored
        classifier.RecordStart("u1:web", trackA, t0.AddHours(8));
        classifier.RecordProgress("u1:web", TimeSpan.FromSeconds(190).Ticks);
        var stoppedB = classifier.CompleteAndClassify(
            "u1:web",
            trackB,
            TimeSpan.FromSeconds(10).Ticks,
            false,
            "jf",
            t0.AddHours(8).AddSeconds(10));
        Assert.NotNull(stoppedB);
        Assert.Equal("itemB", stoppedB!.ServerItemId);
        Assert.Equal("early_skip", stoppedB.EventType);
        Assert.Equal(10, stoppedB.ListenedSeconds);
    }

    [Fact]
    public void SuppressesDuplicateStopWithoutNewStartAndAllowsNewStart()
    {
        var classifier = new PlaybackEventClassifier();
        var track = new TrackSnapshot("itemDup", "u1", "Aaron Hibell", "En Retour", "mbid-dup", 210);
        var t0 = new DateTimeOffset(2026, 12, 29, 17, 30, 0, TimeSpan.Zero);

        classifier.RecordStart("sess-1", track, t0);
        classifier.RecordProgress("sess-1", TimeSpan.FromSeconds(205).Ticks);
        var first = classifier.CompleteAndClassify("sess-1", track, TimeSpan.FromSeconds(205).Ticks, true, "jf", t0.AddSeconds(210));
        Assert.NotNull(first);
        Assert.Equal("completed", first!.EventType);

        // Duplicate PlaybackStopped with no intervening RecordStart must be suppressed.
        var echo = classifier.CompleteAndClassify("sess-1", track, TimeSpan.FromSeconds(205).Ticks, true, "jf", t0.AddSeconds(212));
        Assert.Null(echo);

        // Genuine replay starting with a new RecordStart must be emitted as replayed.
        classifier.RecordStart("sess-2", track, t0.AddMinutes(5));
        var realReplay = classifier.CompleteAndClassify("sess-2", track, TimeSpan.FromSeconds(205).Ticks, true, "jf", t0.AddMinutes(9));
        Assert.NotNull(realReplay);
        Assert.Equal("replayed", realReplay!.EventType);
    }

    [Fact]
    public void MatchesPriorSessionWhenPlaySessionIdChangesOnStop()
    {
        var classifier = new PlaybackEventClassifier();
        var track = new TrackSnapshot("itemSwitch", "u1", "Sam Fender", "Saturday", null, 200);
        var t0 = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

        classifier.RecordStart("u1:play-A", track, t0);
        classifier.RecordProgress("u1:play-A", TimeSpan.FromSeconds(180).Ticks);

        var stopped = classifier.CompleteAndClassify(
            "u1:play-B",
            track,
            TimeSpan.FromSeconds(180).Ticks,
            true,
            "jf",
            t0.AddSeconds(185));
        Assert.NotNull(stopped);
        Assert.Equal("completed", stopped!.EventType);
        Assert.Equal(t0, stopped.PlayedAt);
        Assert.Equal(0, classifier.ActiveSessionCount);
    }
}
