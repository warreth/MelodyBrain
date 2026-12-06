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
}
