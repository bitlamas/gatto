using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//the footer and /context both say how full the window is. with no count from the server and no tokenizer to ask, both say it from gatto's own estimate
[Collection("e2e")]
public sealed partial class FooterContextTests : IDisposable
{
    private readonly TextReader _in = Console.In;
    private readonly TextWriter _out = Console.Out;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-footer-context-").FullName;
    public void Dispose()
    {
        Console.SetIn(_in);
        Console.SetOut(_out);
        try { Directory.Delete(_cwd, recursive: true); } catch { }
    }

    //about two thousand tokens of definition by the estimate
    internal sealed class WordyTool : ITool
    {
        public string Name => "wordy_tool";
        public string Description => new('d', 8_000);
        public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct) => Task.FromResult(new ToolResult("ok"));
    }

    [GeneratedRegex(@"ctx (\d+)%")]
    private static partial Regex Footer();

    [GeneratedRegex(@"context \S [\d,]+ of [\d,]+ tokens \S (\d+)%")]
    private static partial Regex Screen();

    //a resume brings the ratio and the cut of the last session's requests with it, and the next request goes out with both
    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 70)]
    public async Task BEFORE_ANY_READING_THE_FOOTER_AND_THE_CONTEXT_SCREEN_SAY_ONE_PERCENT(bool resumed, int atLeast)
    {
        var tools = new ToolRegistry();
        tools.Register(new WordyTool());
        RichReplHarness? h = null;
        h = new RichReplHarness(_cwd, width: 120, height: 40, tools: tools, contextBudget: 10_000, resumedFrom: resumed ? "a session" : null,
            contextInputs: usage => new ContextInputs("m", "sys", [new ContextPartText("system prompt", ContextGroup.Prefix, "sys")],
                h!.Loop.RequestShape.Tools, [], h.Loop.RequestShape, 10_000, null, usage.Ratio, usage.LastPromptTokens, null));
        if (resumed)
        {
            h.Convo.AddUser(new string('u', 4_000), [new ImageRef(Path.Combine(_cwd, "t.png"), 70, "tt", "image/png")]);
            h.Convo.AddAssistant("", [new ToolCall("c1", "read_file", "{}")]);
            h.Convo.AddToolResult("c1", new ToolResult(new string('t', 12_000)));
            h.Convo.AddAssistant("done", shape: new ShapeMark(4, 1.5));
        }
        h.Keys.Line("/context");

        await h.RunUntilAsync(() => h.Saw("no request yet") && h.FinalFrame().Any(r => Footer().IsMatch(r)));

        var frame = string.Join("\n", h.FinalFrame());
        var screen = int.Parse(Screen().Match(frame).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var footer = int.Parse(Footer().Match(frame).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(screen >= atLeast, frame);
        Assert.InRange(footer, screen - 1, screen + 1);
    }

    private Gatto.Repl.Repl Plain(FakeChatClient client, int window, ReasoningHistory history = ReasoningHistory.All)
    {
        var tools = new ToolRegistry();
        tools.Register(new WordyTool());
        var loop = new AgentLoop(client, tools, new HookBus(), new TestToolContext(_cwd), "m", reasoningHistory: history);
        return new Gatto.Repl.Repl(loop, new Gatto.Core.Session.Conversation("sys"), "generalist", "m", null, client, null, window, _cwd,
            () => Composed.Text("sys"), _ => new Gatto.Repl.RoleSwitchResult(false, "", null, null, "unused"));
    }

    //the plain face has no footer, so its offer reads the same count, the server's own once there is one
    [Theory]
    [InlineData(null, true)]
    [InlineData(100, false)]
    public async Task THE_PLAIN_FACE_OFFERS_COMPACT_BY_THE_WHOLE_REQUEST(int? reported, bool offers)
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", reported is int n ? new Usage(n, 1) : null));
        var written = new StringWriter();
        Console.SetOut(written);
        Console.SetIn(new StringReader("hello\n/quit\n"));

        await Plain(client, 2_300).RunAsync(CancellationToken.None);

        Assert.Equal(offers, written.ToString().Contains("context 85% full", StringComparison.Ordinal));
    }

    //the next request leaves the reasoning of the last reply out under none, so neither figure may hold it
    [Theory]
    [InlineData(ReasoningHistory.All, true)]
    [InlineData(ReasoningHistory.None, false)]
    public async Task THE_OFFER_COUNTS_THE_LAST_REPLY_AS_IT_IS_SENT_BACK(ReasoningHistory history, bool offers)
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.ReasoningDelta(new string('r', 8_000)), new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", new Usage(100, 1)));
        var written = new StringWriter();
        Console.SetOut(written);
        Console.SetIn(new StringReader("hello\n/quit\n"));

        await Plain(client, 2_300, history).RunAsync(CancellationToken.None);

        Assert.Equal(offers, written.ToString().Contains("context 85% full", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ReasoningHistory.All, 21)]
    [InlineData(ReasoningHistory.None, 1)]
    public async Task THE_FOOTER_COUNTS_THE_LAST_REPLY_AS_IT_IS_SENT_BACK(ReasoningHistory history, int percent)
    {
        RichReplHarness? h = null;
        h = new RichReplHarness(_cwd, width: 120, height: 40, contextBudget: 10_000,
            contextInputs: usage =>
            {
                h!.Loop.EnableAutoCompact(null, usage, null);   //the harness arms no loop, so the first command hands it the state the footer reads
                return new ContextInputs("m", "sys", [], [], [], new RequestShape([], null, null, history), 10_000, null, 1.0, null, null);
            });
        h.Loop.UpdateReasoningHistory(history);
        h.Client.EnqueueTurn(new StreamEvent.ReasoningDelta(new string('r', 8_000)), new StreamEvent.TextDelta("the reply"), new StreamEvent.Finished("stop", new Usage(100, 1)));
        h.Keys.Line("/context").Line("hello");

        await h.RunUntilAsync(() => h.Saw("the reply") && h.FinalFrame().Any(r => r.Contains($"ctx {percent}%", StringComparison.Ordinal)));

        Assert.Contains(h.FinalFrame(), r => r.Contains($"ctx {percent}%", StringComparison.Ordinal));
    }

    [Fact]
    public void THE_PLAIN_FACE_S_COMPACTED_LINE_COUNTS_THE_TOOL_DEFINITIONS() =>
        Assert.Matches(@"^compacted \S ctx 20%$", Plain(new FakeChatClient(), 10_000).CompactedLine());

    private sealed class SomeProgress : ISlotsReader
    {
        public Task<SlotProgress?> ReadAsync(CancellationToken ct) => Task.FromResult<SlotProgress?>(new SlotProgress(0, 10, 0, true));
    }

    //the row is of the prompt about to be read, so an earlier count never stands in for it, since a role switch since then would have changed the prompt
    [Fact]
    public async Task THE_PROGRESS_ROW_S_TOTAL_COUNTS_THE_TOOL_DEFINITIONS_BESIDE_AN_EARLIER_COUNT_TOO()
    {
        var tools = new ToolRegistry();
        tools.Register(new WordyTool());
        ContextUsageState? held = null;
        var h = new RichReplHarness(_cwd, width: 120, tools: tools, contextBudget: 10_000, slotsReader: new SomeProgress(),
            contextInputs: usage =>
            {
                (held = usage).Record(100, 2_000, 1);   //the harness arms no loop, so the count a reply would have left is put here
                return new ContextInputs("m", "sys", [], [], [], new RequestShape([], null, null, ReasoningHistory.All), 10_000, null, 1.0, null, null);
            });
        var shown = new TaskCompletionSource();
        h.Client.HoldNextTurn = _ => shown.Task;
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));
        h.Keys.Line("/context").Line("hello");

        await h.RunUntilAsync(() =>
        {
            if (!h.Saw("10/~")) return false;
            shown.TrySetResult();
            return true;
        });

        Assert.Equal(100, held?.LastPromptTokens);
        Assert.True(h.Saw("10/~2.0k"), h.ScreenText());
    }

    //the results an earlier request cut go out cut, so a history that fits once they are is no reason to ask for a compaction
    [Fact]
    public async Task A_HISTORY_THAT_FITS_AS_IT_GOES_OUT_RAISES_NO_WARNING()
    {
        var h = new RichReplHarness(_cwd, width: 120, contextBudget: 3_000, resumedFrom: "a session");
        h.Convo.AddUser(new string('u', 4_000));
        h.Convo.AddAssistant("", [new ToolCall("c1", "read_file", "{}")]);
        h.Convo.AddToolResult("c1", new ToolResult(new string('t', 12_000)));
        h.Convo.AddAssistant("done", shape: new ShapeMark(4, 1.0));
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("the reply"), new StreamEvent.Finished("stop", null));
        h.Keys.Line("hello");

        await h.RunUntilAsync(() => h.Saw("the reply"));

        Assert.False(h.Saw("run /compact before your next message"), h.ScreenText());
    }
}
