using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class WorkWatchdogTests : IDisposable
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly WorkLimits Limits = new(TokenCap: 1_000, Rounds: 100,
        FirstToken: TimeSpan.FromSeconds(120), Stall: TimeSpan.FromSeconds(30), Tool: TimeSpan.FromSeconds(600), CopyBytes: 1);
    private static readonly ToolCall Call = new("c1", "shell", "{}");

    private readonly HandClock _clock = new();
    private readonly CancellationTokenSource _cts = new();
    private WorkWatchdog? _dog;

    public void Dispose() { _dog?.Dispose(); _cts.Dispose(); }

    //the loop calls through the interface, and the events with a default body exist there alone
    private ITurnObserver Watch(WorkLimits limits) => _dog = new WorkWatchdog(limits, _cts, _clock);

    private static void Text(ITurnObserver dog, int deltas) { for (var i = 0; i < deltas; i++) dog.OnTextDelta("a"); }

    //one round as the loop tells it: the deltas, the server's count when it sends one, the record, one call that answers
    private static void Round(ITurnObserver dog, int deltas, int? usage)
    {
        Text(dog, deltas);
        if (usage is int n) dog.OnUsage(new Usage(0, n));
        dog.OnToolCallsRecorded([Call]);
        dog.OnToolCallStart(Call);
        dog.OnToolResult(Call, new ToolResult("ok"));
    }

    private void Kept() { Assert.Equal(WorkStop.None, _dog!.Stop); Assert.False(_cts.IsCancellationRequested); }

    private void Cut(WorkStop kind) { Assert.Equal(kind, _dog!.Stop); Assert.True(_cts.IsCancellationRequested); }

    [Fact]
    public void ONE_LONG_ANSWER_IS_CUT_WHILE_IT_RUNS()
    {
        var dog = Watch(Limits);
        Text(dog, 1_000);
        Kept();
        dog.OnTextDelta("a");
        Cut(WorkStop.Tokens);
        Assert.Equal(1_001, _dog!.Generated);
    }

    [Fact]
    public void EVERY_KIND_OF_DELTA_COUNTS()
    {
        var dog = Watch(Limits with { TokenCap = 3 });
        dog.OnTextDelta("a");
        dog.OnReasoningDelta("b");
        dog.OnToolCallDelta("shell");
        Kept();
        dog.OnToolCallDelta(null, "{");
        Cut(WorkStop.Tokens);
    }

    [Fact]
    public void THE_SERVERS_COUNT_REPLACES_THE_DELTAS_OF_ITS_ROUND()
    {
        var dog = Watch(Limits);
        Round(dog, 100, 80);
        Round(dog, 100, 100);
        Round(dog, 100, 120);
        Assert.Equal(300, _dog!.Generated);
        Kept();
    }

    [Fact]
    public void THE_CAP_COUNTS_OVER_THE_ROUNDS()
    {
        var dog = Watch(Limits with { TokenCap = 250 });
        Round(dog, 100, 80);
        Round(dog, 100, 100);
        Text(dog, 70);
        Kept();
        Text(dog, 1);
        Cut(WorkStop.Tokens);
    }

    [Fact]
    public void A_ROUND_WITH_NO_COUNT_KEEPS_ITS_DELTAS()
    {
        var dog = Watch(Limits);
        Round(dog, 40, null);
        Round(dog, 100, 10);
        Round(dog, 5, null);
        Round(dog, 100, 10);
        Assert.Equal(65, _dog!.Generated);
    }

    [Fact]
    public void THE_SERVERS_COUNT_NEVER_CUTS_THE_ANSWER_IT_COUNTS()
    {
        var dog = Watch(Limits with { TokenCap = 250 });
        Round(dog, 100, 400);
        Kept();
        dog.OnTextDelta("a");
        Cut(WorkStop.Tokens);
    }

    [Fact]
    public void SILENCE_BEFORE_THE_FIRST_TOKEN_IS_CUT_AT_ITS_OWN_ALLOWANCE()
    {
        Watch(Limits);
        _clock.Advance(Limits.FirstToken - Second);
        Kept();
        _clock.Advance(Second);
        Cut(WorkStop.Stall);
        Assert.Equal(Limits.FirstToken, _dog!.Waited);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("reasoning")]
    [InlineData("call")]
    public void SILENCE_AFTER_A_DELTA_IS_CUT_AT_THE_STALL(string kind)
    {
        var dog = Watch(Limits);
        _clock.Advance(Second);
        if (kind == "text") dog.OnTextDelta("a");
        else if (kind == "reasoning") dog.OnReasoningDelta("a");
        else dog.OnToolCallDelta("shell");
        _clock.Advance(Limits.Stall - Second);
        Kept();
        _clock.Advance(Second);
        Cut(WorkStop.Stall);
        Assert.Equal(Limits.Stall, _dog!.Waited);
    }

    [Fact]
    public void A_LONG_READ_THE_SERVER_REPORTS_IS_NOT_A_STALL()
    {
        var dog = Watch(Limits);
        Text(dog, 1);
        for (var i = 1; i <= 10; i++)
        {
            dog.OnPromptProgress(1_000, i * 100);
            _clock.Advance(Limits.FirstToken - Second);
        }
        Kept();
        _clock.Advance(Second);
        Cut(WorkStop.Stall);
    }

    [Fact]
    public void THE_PROMPT_READ_AGAIN_AFTER_A_TOOL_GETS_THE_FIRST_TOKENS_ALLOWANCE()
    {
        var dog = Watch(Limits);
        Round(dog, 1, null);
        _clock.Advance(Limits.Stall + Second);
        Kept();
        _clock.Advance(Limits.FirstToken - Limits.Stall - Second);
        Cut(WorkStop.Stall);
    }

    [Fact]
    public void THE_ROUNDS_ARE_CUT_AT_THEIR_NUMBER_AND_NOT_ONE_LATER()
    {
        var dog = Watch(Limits with { Rounds = 3 });
        Round(dog, 1, 1);
        Round(dog, 1, 1);
        Kept();
        Text(dog, 1);
        dog.OnToolCallsRecorded([Call, Call]);
        Cut(WorkStop.Rounds);
        Assert.Equal(3, _dog!.Rounds);
        Assert.Equal(TimeSpan.Zero, _dog.Waited);
    }

    [Fact]
    public void A_TOOL_INSIDE_ITS_ALLOWANCE_OUTLIVES_BOTH_SILENCES()
    {
        var dog = Watch(Limits);
        Text(dog, 1);
        dog.OnToolCallStart(Call);
        _clock.Advance(Limits.Tool - Second);
        Kept();
    }

    [Fact]
    public void A_TOOL_PAST_ITS_ALLOWANCE_IS_CUT_WITH_THE_TIME_IT_RAN()
    {
        var dog = Watch(Limits);
        Text(dog, 1);
        _clock.Advance(Second);
        dog.OnToolCallStart(Call);
        _clock.Advance(Limits.Tool);
        Cut(WorkStop.Tool);
        Assert.Equal(Limits.Tool, _dog!.Waited);
    }

    [Fact]
    public void THE_FIRST_CUT_KEEPS_ITS_NAME()
    {
        var dog = Watch(Limits with { TokenCap = 1 });
        Text(dog, 2);
        dog.OnToolCallStart(Call);
        _clock.Advance(Limits.Tool * 2);
        Cut(WorkStop.Tokens);
    }

    [Fact]
    public void A_TURN_THE_USER_STOPPED_IS_NOT_A_CUT()
    {
        var dog = Watch(Limits with { TokenCap = 1 });
        _cts.Cancel();
        Text(dog, 2);
        _clock.Advance(Limits.FirstToken * 2);
        Assert.Equal(WorkStop.None, _dog!.Stop);
    }

    [Fact]
    public void A_TURN_THAT_ENDED_IS_NOT_CUT_LATER()
    {
        var dog = Watch(Limits);
        Text(dog, 1);
        _dog!.Dispose();
        dog.OnToolResult(Call, new ToolResult("late"));
        _clock.Advance(Limits.FirstToken * 2);
        Kept();
    }

    [Fact]
    public void THE_CHARACTERS_ARE_COUNTED_BY_KIND()
    {
        var dog = Watch(Limits);
        dog.OnTextDelta("four");
        dog.OnReasoningDelta("thirteen more");
        dog.OnToolCallDelta("shell", null);
        dog.OnToolCallDelta(null, "{\"command\"");
        Assert.Equal((4L, 13L, 15L), (_dog!.TextChars, _dog.ReasoningChars, _dog.CallChars));
    }

    [Fact]
    public void A_TIMER_THAT_FIRES_EARLY_CUTS_LATER_AND_NOT_NEVER()
    {
        var dog = Watch(Limits);
        Text(dog, 1);
        _clock.Advance(Limits.Stall - Second);
        _clock.FireEarly();
        Kept();
        _clock.Advance(Second * 2);
        Cut(WorkStop.Stall);
    }

    [Fact]
    public async Task THE_SYSTEMS_CLOCK_CUTS_TOO()
    {
        using var ended = new CancellationTokenSource();
        using var dog = new WorkWatchdog(Limits with { FirstToken = TimeSpan.FromMilliseconds(40) }, ended);
        try { await Task.Delay(Gatto.Tests.Fakes.Waits.Bound, ended.Token); } catch (OperationCanceledException) { }
        Assert.Equal(WorkStop.Stall, dog.Stop);
        Assert.True(dog.Waited >= TimeSpan.FromMilliseconds(40), $"cut after {dog.Waited}");
    }

    //a shell call that names no timeout runs 120 seconds and may wait twice more on its pipes, and the model can read that result
    [Fact]
    public void THE_TOOL_ALLOWANCE_LETS_A_SHELL_CALL_END_ON_ITS_OWN_TERMS()
    {
        Assert.True(WorkLimits.Default.Tool >= TimeSpan.FromMilliseconds(120_000 + 2 * ShellTool.DrainGraceMs));
        Assert.Equal((TaskLimits.Default.FirstToken, TaskLimits.Default.Stall), (WorkLimits.Default.FirstToken, WorkLimits.Default.Stall));
    }
}
