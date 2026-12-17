using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Tests;

public sealed class TextNormalizerTests
{
    [Theory]
    [InlineData("Daft Punk feat. Pharrell Williams", "daft punk")]
    [InlineData("Daft Punk, Pharrell Williams & Nile Rodgers", "daft punk")]
    [InlineData("Daft Punk, Pharrell Williams", "daft punk")]
    [InlineData("Daft Punk & Pharrell Williams", "daft punk")]
    [InlineData("Daft Punk x Pharrell Williams", "daft punk")]
    [InlineData("Bazart & Pommelien Thijs", "bazart")]
    [InlineData("The Weeknd featuring Daft Punk", "the weeknd")]
    [InlineData("Simon & Garfunkel", "simon and garfunkel")]
    [InlineData("Above & Beyond", "above and beyond")]
    [InlineData("Chase & Status", "chase and status")]
    [InlineData("Earth, Wind & Fire", "earth wind and fire")]
    [InlineData("Crosby, Stills & Nash", "crosby stills and nash")]
    [InlineData("Tyler, The Creator", "tyler the creator")]
    [InlineData("Hootie & the Blowfish", "hootie and the blowfish")]
    [InlineData("With Confidence", "with confidence")]
    public void PrimaryArtistKeyCollapsesFeaturedCredits(string value, string expected)
    {
        Assert.Equal(expected, TextNormalizer.PrimaryArtistKey(value));
    }

    [Fact]
    public void BuildFtsPrefixMatchOnlyPrefixesTheLastToken()
    {
        var match = TextNormalizer.BuildFtsPrefixMatch("Daft Punk One More Tim");
        Assert.Equal("\"daft\" \"punk\" \"one\" \"more\" tim*", match);
    }

    [Fact]
    public void EditDistanceStopsAtTheBudget()
    {
        Assert.Equal(1, TextNormalizer.EditDistance("one more tim", "one more time", 2));
        Assert.Equal(1, TextNormalizer.EditDistance("one more tim", "one more time", 0));
        Assert.Equal(3, TextNormalizer.EditDistance("completely different", "one more time", 2));
    }

    [Theory]
    [InlineData("One More Time - Radio Edit", "one more time")]
    [InlineData("Sandstorm - Club Mix", "sandstorm")]
    [InlineData("Days To Come - Extended Mix", "days to come")]
    [InlineData("Amsterdam - Acoustic Version", "amsterdam")]
    [InlineData("Track - Radio Edit - Remastered 2012", "track")]
    [InlineData("Life's Coming in Slow - from GRAN TURISMO 7", "life s coming in slow")]
    [InlineData("Life’s Coming in Slow", "life s coming in slow")]
    public void NormalizeStripsTrailingEditionSuffixes(string value, string expected)
    {
        Assert.Equal(expected, TextNormalizer.Normalize(value));
    }

    [Fact]
    public void TrackResolverFallsBackToPrimaryArtistAndStripsEditionSuffixes()
    {
        using var store = new BrainStore(TestPaths.DevBundle);
        using var lease = store.Acquire();
        var resolver = new TrackResolver();

        var resolved = resolver.Resolve(lease.Snapshot, new MelodyBrain.Api.Models.SeedInput
        {
            Artist = "Daft Punk, Special Guest",
            Title = "One More Time - Radio Edit",
        });

        Assert.NotNull(resolved);
        Assert.NotNull(resolved!.Track);
        Assert.Equal(94, resolved.Track!.TrackId);
    }

    [Fact]
    public void RankSearchResultsDemotesEmptyNormalizedTitleTracks()
    {
        var candidates = new[]
        {
            new TrackRecord(1, null, null, 10, "Nothing But Thieves", "(Archive 76)", "nothing but thieves", 2020, 0.99, "alt rock", 0.95),
            new TrackRecord(2, null, null, 10, "Nothing But Thieves", "Amsterdam", "nothing but thieves amsterdam", 2017, 0.95, "alt rock", 0.95),
        };

        var ranked = MelodyBrain.Api.Controllers.TracksController.RankSearchResults(candidates, "Nothing But Thieves", 10);
        Assert.Equal(2, ranked[0].TrackId);
    }

    [Fact]
    public void BrainSnapshotReadScopeAndResolverSkipArtistFallback()
    {
        using var store = new BrainStore(TestPaths.DevBundle);
        using var lease = store.Acquire();
        using var scope = lease.Snapshot.BeginReadScope();
        var resolver = new TrackResolver();

        // Artist exists in bundle ("Daft Punk"), track title does not.
        var withoutFallback = resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Artist = "Daft Punk",
            Title = "Completely Nonexistent Track Title 99999",
        }, allowArtistFallback: false);
        Assert.Null(withoutFallback);

        // Exact track still resolves cleanly inside BeginReadScope.
        var matched = resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Artist = "Daft Punk",
            Title = "One More Time",
        }, allowArtistFallback: false);
        Assert.NotNull(matched);
        Assert.Equal(94, matched!.Track!.TrackId);
    }
}
