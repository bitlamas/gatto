using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class MeasuresTests : IDisposable
{
    private readonly CancellationTokenSource _cut = new();
    private readonly WorkWatchdog _dog;

    public MeasuresTests() => _dog = new WorkWatchdog(WorkLimits.Default, _cut, new HandClock());

    public void Dispose()
    {
        _dog.Dispose();
        _cut.Dispose();
    }

    private Measures Of(params IReadOnlyList<ChatMessage> messages) => Measures.Of(messages, _dog, TimeSpan.FromSeconds(90));

    private static ChatMessage Said(string? text, Usage? usage = null, string? timings = null, params ToolCall[] calls) =>
        new("assistant", text, calls.Length == 0 ? null : calls, Usage: usage, Timings: timings);

    private static ToolCall Call(string id, string arguments, string tool = "shell") => new(id, tool, arguments);

    private static ChatMessage Back(string id, string text, bool error = true) => new("tool", text, ToolCallId: id, IsError: error);

    private static string Timings(int prompt, int promptMs, int? cached, int predicted = 100, int predictedMs = 2_000) =>
        $"{{\"prompt_n\":{prompt},\"prompt_ms\":{promptMs},{(cached is null ? "" : $"\"cache_n\":{cached},")}\"predicted_n\":{predicted},\"predicted_ms\":{predictedMs}}}";

    [Fact]
    public void A_TURNS_FIGURES_ARE_THE_SUMS_OF_ITS_ROUNDS()
    {
        var took = Of(new ChatMessage("user", "do it"),
            Said(null, new Usage(3_000, 100), Timings(3_000, 6_000, 0), Call("1", "{}"), Call("2", "{}")), Back("1", "ok", error: false), Back("2", "ok", error: false),
            Said(null, new Usage(3_400, 250), Timings(300, 1_000, 3_100, 250, 8_000), Call("3", "{}")) with { Stripped = 2 }, Back("3", "ok", error: false),
            Said("done", new Usage(3_300, 60), Timings(100, 1_000, 3_200, 50, 1_000)) with { Stripped = 1, Shape = new ShapeMark(4, 1.0) });
        Assert.Equal((3, 3, 410, 9_700), (took.Rounds, took.Calls, took.Written, took.Read));
        Assert.Equal(400 / 11.0, took.WriteRate!.Value, 6);
        Assert.Equal(new FirstRead(3_000, 500, 0), took.First);
        Assert.Equal(200, took.LaterRate!.Value, 6);
        Assert.Equal(6_300 / 9_700.0, took.CacheShare!.Value, 6);
        Assert.Equal((3_650, true, 3, TimeSpan.FromSeconds(90)), (took.PeakContext, took.Elided, took.Stripped, took.Wall));
        Assert.Empty(took.Errors);
    }

    [Fact]
    public void WHAT_THE_SERVER_DID_NOT_REPORT_IS_ABSENT_AND_NEVER_ZERO()
    {
        var took = Of(Said("a"), Said("b"));
        Assert.Equal((2, 0), (took.Rounds, took.Calls));
        Assert.Equal((null, null, null), (took.Written, took.Read, took.PeakContext));
        Assert.Equal((null, null, null, null, null), (took.ReasoningShare, took.WriteRate, took.First, took.LaterRate, took.CacheShare));
        Assert.Equal((false, 0), (took.Elided, took.Stripped));
        //one round that says nothing takes nothing from what the others said
        Assert.Equal(40, Of(Said("a", new Usage(10, 40)), Said("b")).Written);
    }

    [Fact]
    public void THE_CAPS_OWN_COUNT_HOLDS_THE_ROUND_NO_REPLY_WAS_KEPT_OF()
    {
        _dog.OnTextDelta("a");
        _dog.OnUsage(new Usage(10, 40));
        _dog.OnToolCallsRecorded([Call("1", "{}")]);
        for (var i = 0; i < 25; i++) _dog.OnReasoningDelta("b");
        var took = Of(Said(null, new Usage(10, 40), null, Call("1", "{}")), Back("1", "ok", error: false));
        Assert.Equal((40, 65), (took.Written, took.Counted));
    }

    [Fact]
    public void A_FIRST_READ_SAYS_WHAT_THE_SLOT_HELD()
    {
        Assert.Equal(new FirstRead(200, 400, 13_000), Of(Said("a", timings: Timings(200, 500, 13_000))).First);
        //the first request alone can be the first read
        Assert.Null(Of(Said("a"), Said("b", timings: Timings(200, 500, 0))).First);
        Assert.Null(Of(Said("a", timings: Timings(0, 0, 500))).First);
        Assert.Null(Of(Said("a", timings: Timings(200, 500, 13_000))).LaterRate);
    }

    [Fact]
    public void A_SERVER_THAT_COUNTS_NO_CACHE_GIVES_NO_SHARE()
    {
        var took = Of(Said("a", timings: Timings(200, 500, null)), Said("b", timings: Timings(50, 100, null)));
        Assert.Equal(new FirstRead(200, 400, null), took.First);
        Assert.Equal(500, took.LaterRate);
        Assert.Null(took.CacheShare);
        //a request that does count stands alone in the share
        Assert.Equal(0.75, Of(Said("a", timings: Timings(200, 500, null)), Said("b", timings: Timings(100, 100, 300))).CacheShare);
        Assert.Equal(0, Of(Said("a", timings: Timings(200, 500, 0))).CacheShare);
    }

    [Fact]
    public void THE_SHARE_OF_REASONING_IS_OVER_EVERYTHING_WRITTEN()
    {
        _dog.OnReasoningDelta(new string('r', 500));
        _dog.OnToolCallDelta("write_file", new string('c', 1_988));
        _dog.OnTextDelta("ok");
        Assert.Equal(0.2, Of(Said("ok")).ReasoningShare);
    }

    [Fact]
    public void A_MODEL_THAT_DID_NOT_REASON_HAS_A_SHARE_OF_NONE()
    {
        _dog.OnTextDelta("ok");
        Assert.Equal(0, Of(Said("ok")).ReasoningShare);
    }

    [Fact]
    public void WHAT_FOLLOWS_AN_ERROR_IS_ONE_OF_THREE()
    {
        var failed = Call("1", "{\"path\":\"a.txt\",\"limit\":5}", "read_file");
        ToolError After(params ChatMessage[] next) => Assert.Single(Of([Said(null, calls: [failed]), Back("1", "\n  file not found: a.txt\nmore"), .. next]).Errors);

        ToolError Is(AfterError then, string? reply = null) => new("read_file", "file not found: a.txt", then, reply);
        Assert.Equal(Is(AfterError.SameCall), After(Said(null, calls: [Call("2", "{ \"limit\": 5, \"path\": \"a.txt\" }", "read_file")])));
        Assert.Equal(Is(AfterError.ChangedCall), After(Said(null, calls: [Call("2", "{\"path\":\"b.txt\",\"limit\":5}", "read_file")])));
        Assert.Equal(Is(AfterError.ChangedCall), After(Said(null, calls: [Call("2", failed.ArgumentsJson, "grep")])));
        //a call beside a sentence about the error is still a call, and the same one among others is the same again
        Assert.Equal(Is(AfterError.ChangedCall), After(Said("the file is missing", calls: [Call("2", "{}", "glob")])));
        Assert.Equal(Is(AfterError.SameCall), After(Said(null, calls: [Call("2", "{}", "glob"), failed with { Id = "3" }])));
        Assert.Equal(Is(AfterError.NoCall, "the file is missing"), After(Said("the file is missing\n")));
        Assert.Equal(Is(AfterError.NoCall), After());
        Assert.Equal(Is(AfterError.NoCall), After(Said(" ")));
        //only the next reply decides
        Assert.Equal(Is(AfterError.NoCall, "wait"), After(Said("wait"), Said(null, calls: [failed])));
    }

    //a command that printed nothing first opens its result with the marker, which says nothing of what went wrong
    [Theory]
    [InlineData("\r\n--- stderr ---\r\nthe name 'F' is ambiguous\r\n(exit code 1)", "the name 'F' is ambiguous")]
    [InlineData("--- stderr ---\n\n(exit code 3)", "(exit code 3)")]
    [InlineData("half done\n--- stderr ---\nno such file\n(exit code 1)", "half done")]
    [InlineData("--- stderr ---", "")]
    public void AN_ERRORS_LINE_IS_NEVER_THE_MARKER_OF_THE_SHELL(string result, string line) =>
        Assert.Equal(line, Assert.Single(Of(Said(null, calls: [Call("1", "{}")]), Back("1", result)).Errors).Line);

    //gatto stopped it, so the tool said nothing
    [Fact]
    public void A_CALL_GATTO_CANCELLED_IS_NO_ERROR() =>
        Assert.Empty(Of(Said(null, calls: [Call("1", "{}")]), Back("1", LoopErrors.Cancelled)).Errors);

    //a server can give two rounds the same id, and then the nearest call before the error is the one that failed
    [Fact]
    public void EVERY_ERROR_IS_READ_WITH_ITS_OWN_CALL()
    {
        var (a, b) = (Call("0", "{\"command\":\"a\"}"), Call("0", "{\"command\":\"b\"}"));
        var took = Of(Said(null, calls: [a]), Back("0", "exit 1"), Said(null, calls: [b]), Back("0", "exit 2"), Said(null, calls: [b, Call("1", "{}", "glob")]),
            Back("0", "exit 3"), Back("1", "bad glob"), Said("no"));
        Assert.Equal([("exit 1", AfterError.ChangedCall), ("exit 2", AfterError.SameCall), ("exit 3", AfterError.NoCall), ("bad glob", AfterError.NoCall)], took.Errors.Select(e => (e.Line, e.Then)));
        Assert.Equal(["shell", "shell", "shell", "glob"], took.Errors.Select(e => e.Tool));
    }

    //the check and the work audition read a transcript by the same rules, and only a task can tell a made-up value
    [Fact]
    public void A_WORK_TURNS_SHAPES_HAVE_WORDS_OF_THEIR_OWN_FOR_A_VALUE_MADE_UP()
    {
        ChatMessage[] transcript = [Said(null, calls: [Call("1", "{}", "fly"), Call("2", "{}", "fly"), Call("3", "{}", "fly")])];
        var turn = new TurnResult(default, "length", null, 1, null);
        FailureShape[] seen = [FailureShape.RepeatLoop, FailureShape.FabricatedResult, FailureShape.Runaway, FailureShape.UnknownTool];
        Assert.Equal(seen, Grader.ShapesOf(transcript, turn, ["shell"], invented: true));
        Assert.Equal(seen.Where(s => s != FailureShape.FabricatedResult), Grader.ShapesOf(transcript, turn, ["shell"], invented: false));
        Assert.Equal(["got stuck repeating the same step", "wrote an id the service never gave"], TaskWords.OfWork(seen[..2]));
    }
}
