//assert the rendered frame and its row order. an unreplayed hold still flushes when its using scope disposes, the defect moves a row rather than dropping it
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

[Collection("e2e")]
public class MemoryRichSurfaceTests
{
    private static string BannerRow(string screen) => screen.Split('\n').Single(r => r.Contains("gatto · ", StringComparison.Ordinal));

    [Fact]
    public async Task TheLaunchBannerCarriesTheMemoryNoteAtItsRightEdge_AndNoRowOfItsOwn()
    {
        var h = new RichReplHarness(Path.GetTempPath(), memoryAside: Gatto.Core.Memory.MemoryIndex.Aside(22, 27));
        h.Keys.Line("/quit");

        await h.RunAsync();

        var screen = h.ScreenText();
        var row = BannerRow(screen);
        Assert.EndsWith("memory index: 22 of 49 facts shown", row.TrimEnd(), StringComparison.Ordinal);
        Assert.Equal(100, Gatto.Terminal.UnicodeWidth.Of(row.TrimEnd()));
        Assert.Single(screen.Split('\n'), r => r.Contains("memory", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheBannerOfANewSessionCarriesTheNoteItsRecomposeHandsBack()
    {
        var h = new RichReplHarness(Path.GetTempPath()) { RecomposeAside = Gatto.Core.Memory.MemoryIndex.Aside(3, 1) };
        h.Keys.Line("/new").Line("/quit");

        await h.RunAsync();

        Assert.EndsWith("memory index: 3 of 4 facts shown", BannerRow(h.ScreenText()).TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALaunchThatListsEveryFact_SaysNothingAboutMemory()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/quit");

        await h.RunAsync();

        Assert.DoesNotContain("memory", h.ScreenText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWarningLandsUnderTheBanner_NotLost()
    {
        //assert the row and its order, the recompose warning is replayed under the banner the rotation paints
        var h = new RichReplHarness(Path.GetTempPath());
        var warned = false;
        h.Recompose = () =>
        {
            if (!warned) { warned = true; h.Warn.Warn("context files not re-read — .gatto.json is not valid JSON"); }
            return "sys";
        };
        h.Keys.Line("/new").Line("/quit");

        await h.RunAsync();

        var screen = h.ScreenText();
        var iWarn = screen.IndexOf("context files not re-read", StringComparison.Ordinal);
        var iBanner = screen.IndexOf("gatto · ", StringComparison.Ordinal);
        Assert.True(iWarn >= 0, $"the degrade warning never reached the frame:\n{screen}");
        Assert.True(iBanner >= 0 && iWarn > iBanner, $"the warning should sit under the banner:\n{screen}");
    }

    //the harness Warnings list stays empty by design, the rich loop routes the sink to the renderer for the whole session
}
