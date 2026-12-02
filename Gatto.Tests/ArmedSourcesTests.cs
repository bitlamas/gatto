using Gatto.Core.Tools;

namespace Gatto.Tests;

public class ArmedSourcesTests
{
    [Fact]
    public void A_NULL_ORIGIN_IS_A_BUILT_IN_AND_ALWAYS_ON()
    {
        var armed = new ArmedSources(["web_search"]);
        Assert.True(armed.IsOn(null));
        Assert.False(armed.IsOn("web_search"));
        Assert.True(armed.IsOn("undo"));
    }

    [Fact]
    public void OFF_THEN_ON_MOVES_ONE_SOURCE_ALONE()
    {
        var armed = new ArmedSources();
        armed.Set("web_search", on: false);
        armed.Set("cards", on: false);
        Assert.False(armed.IsOn("cards"));
        Assert.False(armed.IsOn("web_search"));
        armed.Set("web_search", on: true);
        Assert.True(armed.IsOn("web_search"));
        Assert.False(armed.IsOn("cards"));
    }
}
