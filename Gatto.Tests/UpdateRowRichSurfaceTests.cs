//assert the frame the person sees, the note stands where the eye is at launch and the launch timer can still find it
using Gatto.Cli.Update;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

[Collection("e2e")]
public class UpdateRowRichSurfaceTests
{
    private static readonly UpdateState State = new(DateTimeOffset.UnixEpoch, "v0.4.2", false);

    private static Gatto.Core.Aside Note() => UpdateCheck.Notice(State, "gatto v0.4.2 is available, run gatto update", note: false);

    private static string RowOf(IReadOnlyList<string> frame, string text) =>
        frame.Single(r => r.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task A_LAUNCH_shows_the_update_at_the_banners_edge_first_and_memorys_note_after_it()
    {
        var counted = 0;
        var h = new RichReplHarness(Path.GetTempPath(), memoryAside: Gatto.Core.Memory.MemoryIndex.Aside(22, 27), updateNotice: Note(), updateCounted: () => counted++);
        h.Keys.Line("/quit");

        await h.RunAsync();

        var frame = h.FinalFrame();
        var banner = RowOf(frame, "gatto · ");
        Assert.EndsWith("v0.4.2 is available, run gatto update", banner.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain(frame, r => r.Contains("memory index", StringComparison.Ordinal));
        //the first step puts memory's note up, the second takes it away, and a third finds nothing
        Assert.True(h.DropAside());
        Assert.True(h.DropAside());
        Assert.False(h.DropAside());
        //the typed /quit is the line that spends the showing
        Assert.Equal(1, counted);
    }

    [Fact]
    public async Task TWO_TYPED_LINES_SPEND_ONE_SHOWING()
    {
        var counted = 0;
        var h = new RichReplHarness(Path.GetTempPath(), updateNotice: Note(), updateCounted: () => counted++);
        h.Keys.Line("/new").Line("/quit");

        await h.RunAsync();

        Assert.Equal(1, counted);
    }

    [Fact]
    public async Task A_RESUMED_LAUNCH_shows_the_update_at_the_dividers_edge_above_the_composer()
    {
        var h = new RichReplHarness(Path.GetTempPath(), resumedFrom: "an earlier session", updateNotice: Note());
        h.Keys.Line("/quit");

        await h.RunAsync();

        var divider = RowOf(h.FinalFrame(), "resumed from an earlier session");
        Assert.EndsWith("v0.4.2 is available, run gatto update", divider.TrimEnd(), StringComparison.Ordinal);
        Assert.True(h.DropAside());
        Assert.False(h.DropAside());
    }
}
