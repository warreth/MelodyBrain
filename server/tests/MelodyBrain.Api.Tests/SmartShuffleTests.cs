using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Tests;

public sealed class SmartShuffleTests
{
    [Fact]
    public static void ShuffleAndInterleaveKeepArtistsApartAndAvoidDuplicates()
    {
        var original = new List<SmartShuffleTrack>
        {
            Track("a1", "A"), Track("a2", "A"), Track("a3", "A"),
            Track("b1", "B"), Track("c1", "C"), Track("d1", "D"),
        };
        var shuffled = SmartShuffleService.Shuffle(original, new Random(4));
        Assert.Equal(original.Count, shuffled.Count);
        for (var index = 1; index < shuffled.Count; index++)
        {
            Assert.NotEqual(
                TextNormalizer.PrimaryArtistKey(shuffled[index - 1].Artist),
                TextNormalizer.PrimaryArtistKey(shuffled[index].Artist));
        }

        var recommendations = new List<SmartShuffleTrack>
        {
            Track("r1", "R", "recommendation"),
            Track("r2", "S", "recommendation"),
            Track("r3", "T", "recommendation"),
        };
        var mixed = SmartShuffleService.Interleave(shuffled, recommendations, 3);
        Assert.Equal(shuffled.Count + recommendations.Count, mixed.Count);
        Assert.Equal(mixed.Count, mixed.Select(item => item.ServerId).Distinct().Count());
        Assert.Contains(mixed, item => item.Source == "recommendation");
        Assert.Equal(mixed.Count - 3, mixed.Count(item => item.Source == "original"));
    }

    [Fact]
    public static void InterleavePreservesReplacedTracks()
    {
        var original = new List<SmartShuffleTrack>
        {
            Track("a1", "A"),
            Track("a2", "A"),
            Track("b1", "B"),
        };

        var mixed = SmartShuffleService.Interleave(original, [], 3);

        Assert.Equal(3, mixed.Count);
        Assert.Equal(
            new[] { "a1", "b1", "a2" },
            mixed.Select(item => item.ServerId).ToArray());
    }

    private static SmartShuffleTrack Track(
        string serverId,
        string artist,
        string source = "original") => new()
    {
        ServerId = serverId,
        Title = serverId,
        Artist = artist,
        Source = source,
        InLibrary = true,
    };
}
