using MelodyBrain.Api.Engine;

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
}
