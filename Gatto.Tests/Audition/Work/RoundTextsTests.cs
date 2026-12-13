using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class RoundTextsTests : IDisposable
{
    private static readonly WorkLimits Limits = new(TokenCap: 1_000_000, Rounds: 100, FirstToken: TimeSpan.FromSeconds(120), Stall: TimeSpan.FromSeconds(30), Tool: TimeSpan.FromSeconds(600), CopyBytes: 1);
    private static readonly ToolCall Call = new("c1", "shell", "{}");

    private readonly HandClock _clock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly WorkWatchdog _dog;
    private readonly RoundTexts _texts;

    public RoundTextsTests()
    {
        _dog = new WorkWatchdog(Limits, _cts, _clock);
        _texts = new RoundTexts(_dog);
    }

    public void Dispose()
    {
        _dog.Dispose();
        _cts.Dispose();
    }

    private static string Again(string block, int times) => string.Concat(Enumerable.Repeat(block, times));

    [Fact]
    public void EACH_ROUND_IS_READ_ALONE_AND_THE_LONGEST_OF_EACH_KIND_IS_KEPT()
    {
        _texts.OnReasoningDelta(Again("lorvane ", 300));
        _texts.OnTextDelta(Again("kelmor. ", 500));
        _texts.OnToolCallDelta("shell", Again("0123456789", 300), index: 0);
        _texts.OnToolCallDelta("write_file", Again("01234567890", 300), index: 1);
        _texts.OnToolCallsRecorded([Call]);
        _texts.OnReasoningDelta(Again("tambus and ", 400));
        _texts.OnTextDelta(Again("vintor. ", 300));
        _texts.EndRound();
        _texts.OnReasoningDelta("a word");
        _texts.EndRound();

        var cycle = new CallCycle(1, 3, 1);
        Assert.Equal(new TurnReadings(cycle, new TextRepeat(11, 4_400), new TextRepeat(8, 4_000), new CallRepeat("write_file", new TextRepeat(11, 3_300))), _texts.Found(cycle));
    }

    //half of a block in each of two rounds is no block
    [Fact]
    public void A_ROUND_STARTS_WITH_NOTHING_OF_THE_ONE_BEFORE()
    {
        for (var i = 0; i < 2; i++)
        {
            _texts.OnReasoningDelta(Again("lorvane ", 150));
            _texts.OnTextDelta(Again("kelmor. ", 150));
            _texts.OnToolCallDelta("shell", Again("0123456789", 120));
            _texts.OnToolCallsRecorded([Call]);
        }
        Assert.Equal(new TurnReadings(), _texts.Found(null));
    }

    //a server can name a call once and then send its arguments alone
    [Fact]
    public void A_CALL_KEEPS_ITS_NAME_AND_ITS_PIECES_BY_ITS_PLACE()
    {
        _texts.OnToolCallDelta("write_file", "{", index: 1);
        for (var i = 0; i < 300; i++)
        {
            _texts.OnToolCallDelta(null, "x", index: 0);
            _texts.OnToolCallDelta(null, "0123456789", index: 1);
        }
        _texts.EndRound();
        Assert.Equal(new CallRepeat("write_file", new TextRepeat(10, 3_000)), _texts.Found(null).Call);
    }

    //the limits are the watchdog's, so what the loop tells one it tells the other
    [Fact]
    public void THE_WATCHDOG_HEARS_EVERY_EVENT()
    {
        _texts.OnTextDelta("ab");
        _texts.OnReasoningDelta("abc");
        _texts.OnToolCallDelta("shell", "{}");
        Assert.Equal((2, 3, 7, 3), (_dog.TextChars, _dog.ReasoningChars, _dog.CallChars, _dog.Generated));
        _texts.OnUsage(new Usage(0, 40));
        _texts.OnToolCallsRecorded([Call]);
        Assert.Equal((40, 1), (_dog.Generated, _dog.Rounds));

        _texts.OnToolCallStart(Call);
        Assert.Same(Call, _texts.Started);
        _clock.Advance(TimeSpan.FromSeconds(599));   //the tool's own allowance
        _texts.OnToolResult(Call, new ToolResult("ok"));
        _clock.Advance(TimeSpan.FromSeconds(119));   //the first token's, after a result and again while the server reads
        _texts.OnPromptProgress(10, 5);
        _clock.Advance(TimeSpan.FromSeconds(119));
        _texts.OnWarning("a word of the loop's");
        Assert.Equal(WorkStop.None, _dog.Stop);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(WorkStop.Stall, _dog.Stop);
    }
}
