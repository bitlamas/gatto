//the harness's own oracles, every test built on RichReplHarness is meaningless when they fail. each run drives the whole rich loop, so it takes seconds
using Gatto.Core.Client;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

[Collection("e2e")]
public class RichReplHarnessSmokeTests
{
    [Fact]
    public async Task RichLoop_RunsHeadlessly_AndExitsCleanlyOnQuit()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/quit");

        var exit = await h.RunAsync();

        Assert.Equal(0, exit);
    }

    //the alias resolves above the gate, so the run ends on it exactly as on the declared command
    [Fact]
    public async Task RichLoop_ExitsCleanlyOnTheExitAlias()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/exit");

        var exit = await h.RunAsync();

        Assert.Equal(0, exit);
    }

    //this runs the join between the loop and the clock's pause, an unwired sink leaves every other guard green while the clock counts
    [Fact]
    public async Task RichLoop_ArmsTheModalWaitSink_SoTheTurnClockCanPause()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/quit");

        var exit = await h.RunAsync();

        Assert.Equal(0, exit);
        Assert.True(h.Pump.HasModalWaitSink, "the loop never wired the clock's pause to the pump");
    }

    [Fact]
    public async Task RichLoop_DispatchesAMultiLineScript_InOrder()
    {
        //a queued line must survive a composer rebuild. otherwise multi-step tests quietly run shorter scripts.
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/new").Line("/quit");

        var exit = await h.RunAsync();

        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task RichLoop_PaintsThroughTheLiveRenderer_NotASeam()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/new").Line("/quit");

        await h.RunAsync();

        //the rotation repaints the banner and says nothing of its own
        var screen = h.ScreenText();
        Assert.True(screen.IndexOf("gatto · ", StringComparison.Ordinal) >= 0, $"the banner never reached the frame:\n{screen}");
        Assert.DoesNotContain("new conversation", screen, StringComparison.Ordinal);
    }

    //a turn the test holds and never releases still ends with the run, so a stalled script fails at its bound and never hangs the suite
    [Fact]
    public async Task A_HELD_TURN_THAT_IS_NEVER_RELEASED_FAILS_AT_THE_BOUND()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("never shown"), new StreamEvent.Finished("stop", null));
        h.Client.HoldNextTurn = _ => new TaskCompletionSource().Task;
        h.Keys.Line("hello");

        var run = h.RunUntilAsync(() => false, timeoutMs: 2000);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("the condition never held within 2000ms", ex.Message);
    }

    //the wait's own answer decides, so a staged condition that held and then reads false at a repaint still passes
    [Fact]
    public async Task A_CONDITION_THAT_HELD_PASSES_THOUGH_A_LATER_READ_IS_FALSE()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        var reads = 0;

        await h.RunUntilAsync(() => Interlocked.Increment(ref reads) == 1, timeoutMs: 2000);

        Assert.Equal(1, reads);
    }

    //a session that quits before the condition holds says so, and never names a bound it did not reach
    [Fact]
    public async Task A_SESSION_THAT_ENDS_FIRST_IS_NAMED_AS_THE_CAUSE()
    {
        var h = new RichReplHarness(Path.GetTempPath());
        h.Keys.Line("/quit");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => h.RunUntilAsync(() => false, timeoutMs: 15000).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.StartsWith("the session ended before the condition held", ex.Message, StringComparison.Ordinal);
    }
}
