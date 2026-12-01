using System.Text.Json;
using Gatto.Cli;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

public sealed class RecordingObserver : ITurnObserver
{
    public string Text = "";
    public List<(ToolCall, ToolResult)> Results = new();
    public List<string> Warnings = new();
    public List<Usage> Usages = new();
    public List<string> Events = new();
    public List<int> DeltaIndices = new();
    public List<string> Order = new();
    //what the observer was handed when the round's calls were saved, and a probe run at that moment
    public List<ToolCall>? Recorded;
    public Action? OnRecorded;
    public void OnTextDelta(string t) => Text += t;
    public string Reasoning = "";
    public void OnReasoningDelta(string t) => Reasoning += t;
    //must match ITurnObserver.OnToolCallDelta exactly, otherwise the interface's default body runs and nothing is recorded
    public void OnToolCallDelta(string? name = null, string? partialArguments = null, int index = 0)
    {
        Events.Add("tool_call_delta" + (name is null ? "" : ":" + name));
        DeltaIndices.Add(index);
    }
    public void OnToolCallsRecorded(IReadOnlyList<ToolCall> calls)
    {
        Order.Add("recorded");
        Recorded = calls.ToList();
        OnRecorded?.Invoke();
    }
    //must match ITurnObserver.OnPromptProgress exactly, otherwise the interface's default body runs and nothing is recorded
    public void OnPromptProgress(long total, long processed) => Events.Add($"prompt_progress:{processed}/{total}");
    public void OnToolCallStart(ToolCall c) => Order.Add("start:" + c.Id);
    public void OnToolResult(ToolCall c, ToolResult r) => Results.Add((c, r));
    public void OnWarning(string m) => Warnings.Add(m);
    public void OnUsage(Usage u) => Usages.Add(u);
}

public sealed class EchoTool : ITool
{
    public string Name => "echo";
    public string Description => "echoes";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new ToolResult("echo: " + args.GetProperty("msg").GetString()));
}

public sealed class ThrowingTool : ITool
{
    public string Name => "bomb";
    public string Description => "throws";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        => throw new InvalidOperationException("kaboom");
}

public sealed class ProbeTool(Action onExecute) : ITool
{
    public string Name => "probe";
    public string Description => "records execution";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
    {
        onExecute();
        return Task.FromResult(new ToolResult("probed"));
    }
}

public sealed class CancellingTool(CancellationTokenSource cts) : ITool
{
    public string Name => "cancelling";
    public string Description => "cancels the turn mid-execution";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
    {
        cts.Cancel();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ToolResult("unreachable"));
    }
}

public sealed class ThrowingOceTool : ITool
{
    public string Name => "oce_bomb";
    public string Description => "throws OperationCanceledException without the turn's ct being cancelled";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        => throw new OperationCanceledException("tool-internal cancel, not the user's");
}

//a tool result holding ChatML control tokens (the shape read_file gives for a Jinja template) must survive the strip verbatim
public sealed class TemplateEchoTool : ITool
{
    public string Name => "template_echo";
    public string Description => "returns a chat template fragment";
    public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new ToolResult("<|im_start|>user<|im_end|>"));
}

public class AgentLoopTests
{
    private static (AgentLoop, FakeChatClient, HookBus, Conversation, RecordingObserver) Setup(params ITool[] tools)
    {
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        foreach (var t in tools) reg.Register(t);
        var hooks = new HookBus();
        var loop = new AgentLoop(client, reg, hooks, new TestToolContext(Path.GetTempPath()), "m");
        return (loop, client, hooks, new Conversation(null), new RecordingObserver());
    }

    //the end is the turn's one user record, appended as built, and the resume note waits for the next typed message
    [Fact]
    public async Task A_TURN_STARTED_BY_A_BACKGROUND_END_HOLDS_THAT_ONE_USER_RECORD()
    {
        var (loop, client, _, convo, obs) = Setup();
        var note = new SessionUpdate("the note", new BaselineSources("2026-10-24", null, [], [], "r", "m"), 1);
        convo.SetPendingUpdate(note);
        var record = convo.BackgroundRecord(3, "background task 3 ended · exit 0 · 2s\nbuilt", "exit 0", isError: false);
        client.EnqueueTurn(new StreamEvent.TextDelta("seen"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, record, obs, default);

        var user = Assert.Single(convo.Messages, m => m.Role == "user");
        Assert.Same(record, user);
        Assert.Same(record, convo.Messages[0]);   //the index the turn captured before the append, which the elision protects
        Assert.Equal((3, "exit 0", (SessionUpdate?)null), (user.Background, user.Gloss, user.Update));
        Assert.Same(note, convo.PendingUpdate);
        Assert.Equal("background task 3 ended · exit 0 · 2s", AgentLoop.PromptOf(record));
    }

    [Fact]
    public void AN_IMAGE_RECORD_LEAVES_THE_RESUME_NOTE_FOR_THE_NEXT_TYPED_MESSAGE()
    {
        var convo = new Conversation(null);
        var note = new SessionUpdate("the note", new BaselineSources("2026-10-24", null, [], [], "r", "m"), 1);
        convo.SetPendingUpdate(note);

        var record = convo.ImageRecord("images read this round: a.png (9 bytes)", [new ImageRef("a.png", 9, "ab", "image/png")], "read_file");
        convo.Append(record);

        Assert.Null(record.Update);
        Assert.Same(note, convo.PendingUpdate);
        Assert.Same(note, convo.UserRecord("typed").Update);
    }

    [Fact]
    public async Task A_TYPED_TURN_STILL_TAKES_THE_RESUME_NOTE()
    {
        var (loop, client, _, convo, obs) = Setup();
        var note = new SessionUpdate("the note", new BaselineSources("2026-10-24", null, [], [], "r", "m"), 1);
        convo.SetPendingUpdate(note);
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "typed", obs, default);

        Assert.Same(note, convo.Messages[0].Update);
        Assert.Null(convo.PendingUpdate);
        Assert.Equal("typed", AgentLoop.PromptOf(convo.Messages[0]));
    }

    [Fact]
    public async Task Plain_text_turn_completes()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("hi"), new StreamEvent.Finished("stop", null));
        var outcome = await loop.RunTurnAsync(convo, "hello", obs, default);
        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Equal("hi", obs.Text);
        Assert.Equal("assistant", convo.Messages[^1].Role);
    }

    [Fact]
    public async Task A_prompt_progress_event_reaches_the_observer()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.PromptProgress(15063, 4138),
            new StreamEvent.ToolCallDelta("probe"),
            new StreamEvent.TextDelta("hi"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hello", obs, default);

        Assert.Equal(["prompt_progress:4138/15063", "tool_call_delta:probe"], obs.Events);
    }

    [Fact]
    public async Task Assistant_message_captures_reasoning_content()
    {
        //streamed reasoning_content must accumulate onto the assistant message (history resends it, and the model stops reasoning without it)
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.ReasoningDelta("let me think. "),
            new StreamEvent.ReasoningDelta("2+2=4."),
            new StreamEvent.TextDelta("The answer is 4."),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "what is 2+2?", obs, default);

        var asst = convo.Messages.Single(m => m.Role == "assistant");
        Assert.Equal("The answer is 4.", asst.Content);
        Assert.Equal("let me think. 2+2=4.", asst.ReasoningContent);
    }

    [Fact]
    public async Task Empty_turn_records_no_assistant_message_warns_and_completes()
    {
        //a turn with no text and no tool calls records no assistant message (an empty record makes llama.cpp's chat template reject the replay)
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "hello", obs, default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.DoesNotContain(convo.Messages, m => m.Role == "assistant");
        Assert.Contains(obs.Warnings, w => w.Contains("empty turn"));
    }

    [Fact]
    public async Task PromptSuffix_AppendedToRequestCopy_ButConvoAndJsonlStayPure()
    {
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        var loop = new AgentLoop(client, reg, new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", promptSuffix: "/no_think");
        client.EnqueueTurn(new StreamEvent.TextDelta("hi"), new StreamEvent.Finished("stop", null));

        var convo = new Conversation(null);
        var outcome = await loop.RunTurnAsync(convo, "hello", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        //the suffix goes on the request copy, one space after the text
        var sentUser = client.Requests[0].Messages.Single(m => m.Role == "user");
        Assert.Equal("hello /no_think", sentUser.Content);
        //the stored Conversation and the JSONL keep the message without the suffix
        var storedUser = convo.Messages.Single(m => m.Role == "user");
        Assert.Equal("hello", storedUser.Content);
    }

    [Fact]
    public async Task PromptSuffix_Null_LeavesUserMessageUnchanged()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("hi"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hello", obs, default);

        Assert.Equal("hello", client.Requests[0].Messages.Single(m => m.Role == "user").Content);
    }

    [Fact]
    public async Task UpdateOverrides_ChangesModel_OnTheNextTurn_NotTheOneInFlight()
    {
        //the /role command swaps overrides through this mutator, the loop is never rebuilt mid-session (a rebuild would drop the ToolRegistry, HookBus and IToolContext wiring)
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("first"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "hello", obs, default);
        Assert.Equal("m", client.Requests[0].Model);

        loop.UpdateOverrides("m2", null, null);

        client.EnqueueTurn(new StreamEvent.TextDelta("second"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "hello again", obs, default);
        Assert.Equal("m2", client.Requests[1].Model);
    }

    [Fact]
    public async Task UpdateOverrides_ArmsPromptSuffix_OnTheNextTurn()
    {
        //the /role command sets the model, sampling and thinking body through UpdateOverrides, and the prompt suffix goes through the same mutator
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("first"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "hello", obs, default);
        Assert.Equal("hello", client.Requests[0].Messages.Single(m => m.Role == "user").Content);

        loop.UpdateOverrides("m", null, null, "/think");

        client.EnqueueTurn(new StreamEvent.TextDelta("second"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "hello again", obs, default);
        var sentUser = client.Requests[1].Messages.Where(m => m.Role == "user").Last();
        Assert.Equal("hello again /think", sentUser.Content);
    }

    [Fact]
    public async Task Tool_call_executes_and_loop_continues_until_no_calls()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"yo\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Equal("echo: yo", obs.Results.Single().Item2.Text);
        Assert.Equal(2, client.Requests.Count);
        //the second request to the server must include the tool result message.
        Assert.Contains(client.Requests[1].Messages, m => m.Role == "tool" && m.Content == "echo: yo");
    }

    [Fact]
    public async Task ToolCallDelta_ReachesObserver()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallDelta(),
            new StreamEvent.ToolCallDelta("echo", "{\"msg\":"),
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"yo\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("tool_call_delta", obs.Events);          //a delta with no name must still reach the observer.
        Assert.Contains("tool_call_delta:echo", obs.Events);      //the event must include the tool name once the model streams it.
        Assert.Equal(new[] { 0, 0 }, obs.DeltaIndices);           //the index reaches the observer with every delta
    }

    [Fact]
    public async Task Tool_throw_becomes_error_result_with_message_only()
    {
        var (loop, client, _, convo, obs) = Setup(new ThrowingTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "bomb", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "go", obs, default);

        var (_, result) = obs.Results.Single();
        Assert.True(result.IsError);
        Assert.Equal("kaboom", result.Text);      //the error text must be the exception message only, with no stack trace.
    }

    [Fact]
    public async Task Unknown_tool_and_malformed_args_become_error_results()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "ghost", "{}")),
            new StreamEvent.ToolCallReady(new ToolCall("c2", "echo", "{not json")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("unknown tool: ghost", obs.Results[0].Item2.Text);
        Assert.True(obs.Results[0].Item2.IsError);
        Assert.Contains("malformed tool arguments", obs.Results[1].Item2.Text);
        Assert.True(obs.Results[1].Item2.IsError);
    }

    [Fact]
    public async Task Blocked_tool_call_is_not_executed()
    {
        var executed = false;
        var (loop, client, hooks, convo, obs) = Setup(new ProbeTool(() => executed = true));
        hooks.On(HookEvent.ToolCall, _ => throw new InvalidOperationException("gate refuses"));
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "probe", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "go", obs, default);

        var (_, result) = obs.Results.Single();
        Assert.True(result.IsError);
        Assert.Contains("blocked: gate refuses", result.Text);
        Assert.False(executed);   //when the gate refuses, the tool must not execute.
    }

    [Fact]
    public async Task Cancel_during_tool_execution_balances_transcript_and_survives()
    {
        using var cts = new CancellationTokenSource();
        var (loop, client, _, convo, obs) = Setup(new CancellingTool(cts), new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "cancelling", "{}")),
            new StreamEvent.ToolCallReady(new ToolCall("c2", "echo", "{\"msg\":\"never\"}")),
            new StreamEvent.Finished("tool_calls", null));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, cts.Token);

        Assert.Equal(TurnOutcome.Cancelled, outcome.Outcome);          //a cancellation becomes a Cancelled outcome and the exception never escapes the loop
        var toolMsgs = convo.Messages.Where(m => m.Role == "tool").ToList();
        Assert.Equal(2, toolMsgs.Count);                       //every tool call id needs an answer message even after cancellation.
        Assert.All(toolMsgs, m => Assert.Contains("cancelled", m.Content));
    }

    [Fact]
    public async Task Cancel_during_stream_reports_turn_cancelled_not_truncated()
    {
        //a cancel mid-stream warns turn cancelled
        using var cts = new CancellationTokenSource();
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.TextDelta("part"), new StreamEvent.Finished("stop", null));
        cts.Cancel();

        var outcome = await loop.RunTurnAsync(convo, "go", obs, cts.Token);

        Assert.Equal(TurnOutcome.Cancelled, outcome.Outcome);
        Assert.Contains(obs.Warnings, w => w.Contains("turn cancelled"));
        Assert.DoesNotContain(obs.Warnings, w => w.Contains("turn truncated"));
    }

    private static StreamEvent[] ThreeBegun() =>
    [
        new StreamEvent.ToolCallDelta("echo", "{\"msg\":\"a\"}", 0),
        new StreamEvent.ToolCallDelta("echo", "{\"msg\":\"b\"}", 1),
        new StreamEvent.ToolCallDelta("echo", "{\"ms", 2),
    ];

    [Fact]
    public async Task A_DROPPED_STREAM_WITH_3_CALLS_BEGUN_SAYS_3_DISCARDED()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn([.. ThreeBegun(), new StreamEvent.Truncated()]);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("turn truncated · 3 tool calls discarded, not run", obs.Warnings);
    }

    [Fact]
    public async Task A_CANCEL_MID_STREAM_WITH_3_CALLS_BEGUN_SAYS_3_DISCARDED()
    {
        using var cts = new CancellationTokenSource();
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn([.. ThreeBegun(), new StreamEvent.ToolCallDelta("echo", "g\":\"c\"}", 2), new StreamEvent.Finished("tool_calls", null)]);
        var seen = 0;
        var probe = new CancelAtObserver(obs, () => { if (++seen == 3) cts.Cancel(); });

        var outcome = await loop.RunTurnAsync(convo, "go", probe, cts.Token);

        Assert.Equal(TurnOutcome.Cancelled, outcome.Outcome);
        Assert.Contains("turn cancelled · 3 tool calls discarded, not run", obs.Warnings);
    }

    //forwards to a recording observer and runs an action at each tool call delta, so a test can cancel mid-stream
    private sealed class CancelAtObserver(RecordingObserver inner, Action onDelta) : ITurnObserver
    {
        public void OnTextDelta(string text) => inner.OnTextDelta(text);
        public void OnReasoningDelta(string text) => inner.OnReasoningDelta(text);
        public void OnToolCallDelta(string? name = null, string? partialArguments = null, int index = 0)
        {
            inner.OnToolCallDelta(name, partialArguments, index);
            onDelta();
        }
        public void OnToolCallStart(ToolCall call) => inner.OnToolCallStart(call);
        public void OnToolResult(ToolCall call, ToolResult result) => inner.OnToolResult(call, result);
        public void OnWarning(string message) => inner.OnWarning(message);
        public void OnUsage(Usage usage) => inner.OnUsage(usage);
    }

    [Fact]
    public async Task A_DROP_BEFORE_ANY_CALL_SAYS_TURN_TRUNCATED_ALONE()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.TextDelta("part"), new StreamEvent.ToolCallDelta(), new StreamEvent.Truncated());

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("turn truncated", obs.Warnings);
    }

    [Fact]
    public async Task ONE_CALL_BEGUN_SAYS_1_TOOL_CALL()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.ToolCallDelta("echo", "{\"m", 0), new StreamEvent.Truncated());

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("turn truncated · 1 tool call discarded, not run", obs.Warnings);
    }

    [Fact]
    public async Task THE_RECORDED_CALLS_REACH_THE_OBSERVER_AFTER_THE_SAVE_AND_BEFORE_THE_FIRST_START()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "sessions"));
            var (loop, client, _, _, obs) = Setup(new EchoTool());
            loop.OnRoundPersisted = new SessionStore(home, cwd).Save;
            var calls = new[] { new ToolCall("c1", "echo", "{\"msg\":\"a\"}"), new ToolCall("c2", "echo", "{\"msg\":\"b\"}") };
            client.EnqueueTurn(new StreamEvent.ToolCallReady(calls[0]), new StreamEvent.ToolCallReady(calls[1]), new StreamEvent.Finished("tool_calls", null));
            client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
            string? seen = null;
            obs.OnRecorded = () => seen = RoundPersistenceTests.OnDisk(home, cwd);

            await loop.RunTurnAsync(new Conversation("sys"), "go", obs, default);

            Assert.Equal(calls, obs.Recorded);
            RoundPersistenceTests.AssertAskedAndUnanswered(seen, "c2");   //the file held the calls, unanswered, when the observer was told
            Assert.Equal(new[] { "recorded", "start:c1", "start:c2" }, obs.Order);
        }
        finally
        {
            Directory.Delete(home, true);
            Directory.Delete(cwd, true);
        }
    }

    [Fact]
    public async Task A_CANCEL_AFTER_THE_STREAM_SAYS_REMAINING_CALLS_CANCELLED()
    {
        using var cts = new CancellationTokenSource();
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"a\"}")), new StreamEvent.Finished("tool_calls", null));
        obs.OnRecorded = cts.Cancel;

        await loop.RunTurnAsync(convo, "go", obs, cts.Token);

        Assert.Contains("turn cancelled · remaining tool calls cancelled, not run", obs.Warnings);
    }

    [Fact]
    public void NO_LINE_HOLDS_AN_EM_DASH()
    {
        var source = File.ReadAllText(Path.Combine(Census.SourceTree.RepoRoot(), "Gatto", "Core", "Loop", "TurnLines.cs"));
        var lines = source.Split('\n').Where(l => l.Contains("discarded, not run") || l.Contains("remaining tool calls cancelled")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.DoesNotContain("—", l));
    }

    [Fact]
    public async Task Truncated_stream_discards_pending_calls_and_marks_text()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.TextDelta("part"),
            new StreamEvent.ToolCallDelta("echo", "{\"m", 0),
            new StreamEvent.Truncated());

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(TurnOutcome.Truncated, outcome.Outcome);
        Assert.Empty(obs.Results);                       //a truncated turn must execute no tool.
        Assert.Contains("[truncated]", convo.Messages[^1].Content);
        Assert.Contains(obs.Warnings, w => w.Contains("1 tool call discarded"));
    }

    [Fact]
    public async Task Finished_items_land_on_the_assistant_record()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null, Items: "[1]"));

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal("[1]", convo.Messages[^1].OutputItems);
    }

    [Fact]
    public async Task Truncated_round_records_no_items()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.TextDelta("par"), new StreamEvent.Truncated());

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Null(convo.Messages[^1].OutputItems);
    }

    //the provider's own sentence is why the stream ended, so it is the turn's error and the discarded line still shows
    [Fact]
    public async Task Truncated_said_is_a_warning_row()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(new StreamEvent.TextDelta("par"), new StreamEvent.Truncated("endpoint x: busy"));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        var said = obs.Warnings.IndexOf("endpoint x: busy");
        Assert.True(said >= 0);
        Assert.True(obs.Warnings.FindIndex(w => w.Contains("turn truncated")) is int cut && cut >= 0 && cut < said);
        Assert.Contains("[truncated]", convo.Messages[^1].Content);
        Assert.Null(convo.Messages[^1].OutputItems);
        Assert.Equal("endpoint x: busy", outcome.LastError);
        Assert.Equal("endpoint x: busy", loop.LastStreamSaid);
    }

    [Fact]
    public async Task FinishReasonLength_EmitsWarning()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("half an answe"), new StreamEvent.Finished("length", null));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Contains(obs.Warnings, w => w.Contains("token limit"));
    }

    [Fact]
    public async Task FinishReason_NonLength_ReportsUsageWithoutWarning()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("hi"), new StreamEvent.Finished("stop", new Usage(1, 2)));

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.DoesNotContain(obs.Warnings, w => w.Contains("token limit"));
    }

    //usage reports on every finish reason, so a length-truncated response still fires the usage and the token-limit warning
    [Fact]
    public async Task FinishReasonLength_WithUsage_FiresBothUsageAndWarning()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("half an answe"), new StreamEvent.Finished("length", new Usage(10, 20)));

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains(obs.Warnings, w => w.Contains("token limit"));
        Assert.Contains(obs.Usages, u => u.PromptTokens == 10 && u.CompletionTokens == 20);
    }

    //usage and timings must reach the stored assistant record (this proves the wiring end to end)
    [Fact]
    public async Task Completed_turn_stamps_usage_and_timings_onto_the_convo_record()
    {
        var (loop, client, _, convo, obs) = Setup();
        var timings = "{\"predicted_per_second\":12.3}";
        client.EnqueueTurn(new StreamEvent.TextDelta("hi"),
            new StreamEvent.Finished("stop", new Usage(3, 4), timings));

        await loop.RunTurnAsync(convo, "go", obs, default);

        var last = convo.Messages[^1];
        Assert.Equal(new Usage(3, 4), last.Usage);
        Assert.Equal(timings, last.Timings);
    }

    [Fact]
    public async Task HookOce_WithoutUserCancel_IsNotReportedCancelled()
    {
        var (loop, client, hooks, convo, obs) = Setup(new EchoTool());
        hooks.On(HookEvent.ToolCall, _ => throw new OperationCanceledException());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"yo\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.NotEqual(TurnOutcome.Cancelled, outcome.Outcome);
        var (_, result) = obs.Results.Single();
        Assert.True(result.IsError);              //a hook cancel blocks the tool and the result is an error
        //a hook's cancellation is a genuine block, so the blocked: prefix stays reserved for hook throws
        Assert.StartsWith("blocked: ", result.Text);
    }

    [Fact]
    public async Task ToolOce_WithoutUserCancel_IsNotReportedCancelled()
    {
        var (loop, client, _, convo, obs) = Setup(new ThrowingOceTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "oce_bomb", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.NotEqual(TurnOutcome.Cancelled, outcome.Outcome);
        var (_, result) = obs.Results.Single();
        Assert.True(result.IsError);
        //a tool's own cancellation is an ordinary tool error, the blocked: prefix stays for hook throws only
        Assert.Equal("tool-internal cancel, not the user's", result.Text);
    }

    [Fact]
    public async Task MaxRounds_StopsWithoutExecutingPendingCalls_AndReturnsTruncated()
    {
        //the capped round's call is refused, and a closing round that calls again ends the turn Truncated with neither call run
        var executed = false;
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        reg.Register(new ProbeTool(() => executed = true));
        var loop = new AgentLoop(client, reg, new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", maxRounds: 1);
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "probe", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c2", "probe", "{}")),
            new StreamEvent.Finished("tool_calls", null));

        var outcome = await loop.RunTurnAsync(new Conversation(null), "go", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Truncated, outcome.Outcome);
        Assert.Equal(TruncationKind.Length, outcome.Truncation);
        Assert.False(executed);
        Assert.Equal(2, client.Requests.Count);   //one closing request and no more
    }

    //a loop capped at 3 whose first rounds each call the probe once, ids r1 and on
    private static (AgentLoop Loop, FakeChatClient Client, Conversation Convo, Func<int> Ran) CappedAt3(int probeRounds, HookBus? hooks = null)
    {
        var ran = 0;
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        reg.Register(new ProbeTool(() => ran++));
        var loop = new AgentLoop(client, reg, hooks ?? new HookBus(), new TestToolContext(Path.GetTempPath()), "m", maxRounds: 3);
        for (var i = 1; i <= probeRounds; i++)
            client.EnqueueTurn(
                new StreamEvent.ToolCallReady(new ToolCall($"r{i}", "probe", "{}")),
                new StreamEvent.Finished("tool_calls", null));
        return (loop, client, new Conversation(null), () => ran);
    }

    private static ChatMessage ResultOf(Conversation convo, string id) => convo.Messages.Single(m => m.Role == "tool" && m.ToolCallId == id);

    [Fact]
    public async Task A_CALL_AT_THE_CAP_IS_NOT_RUN_AND_A_CLOSING_ROUND_TAKES_THE_ANSWER()
    {
        var (loop, client, convo, ran) = CappedAt3(3);
        client.EnqueueTurn(new StreamEvent.TextDelta("the answer"), new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "go", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Equal(4, outcome.Rounds);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(2, ran());
        var refused = ResultOf(convo, "r3");
        Assert.Equal(LoopErrors.TurnLimitLast, refused.Content);
        Assert.True(refused.IsError);
        Assert.Equal("the answer", convo.Messages[^1].Content);
    }

    [Fact]
    public async Task THREE_CALLS_AT_THE_CAP_ARE_TOLD_TO_ANSWER_ONCE_ON_THE_LAST()
    {
        var (loop, client, convo, ran) = CappedAt3(2);
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("a", "probe", "{}")),
            new StreamEvent.ToolCallReady(new ToolCall("b", "probe", "{}")),
            new StreamEvent.ToolCallReady(new ToolCall("c", "probe", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), default);

        Assert.Equal(2, ran());
        Assert.Equal(
            new[] { LoopErrors.TurnLimit, LoopErrors.TurnLimit, LoopErrors.TurnLimitLast },
            new[] { "a", "b", "c" }.Select(id => ResultOf(convo, id).Content));
        Assert.Equal("turn limit reached: this call was not run.", LoopErrors.TurnLimit);
        Assert.Equal("turn limit reached: this call was not run. No more calls will run. Reply with the answer to the task.", LoopErrors.TurnLimitLast);
    }

    [Fact]
    public async Task THE_CLOSING_REQUEST_REPEATS_THE_CAP_REQUEST_BYTE_FOR_BYTE()
    {
        var (loop, client, convo, _) = CappedAt3(3);
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        //a request can hold the live message list, so each is copied as it goes out
        var sent = new List<(string[] Messages, string Tools)>();
        client.OnRequest = () =>
        {
            var r = client.Requests[^1];
            sent.Add(([.. r.Messages.Select(m => JsonSerializer.Serialize(m))], JsonSerializer.Serialize(r.Tools)));
        };

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), default);

        var (third, fourth) = (sent[2], sent[3]);
        Assert.True(fourth.Messages.Length > third.Messages.Length);
        Assert.Equal(third.Messages, fourth.Messages.Take(third.Messages.Length));
        Assert.Equal(third.Tools, fourth.Tools);
    }

    [Fact]
    public async Task A_CLOSING_ROUND_THAT_CALLS_AGAIN_ENDS_TRUNCATED_AT_THE_LIMIT()
    {
        var (loop, client, convo, ran) = CappedAt3(4);

        var outcome = await loop.RunTurnAsync(convo, "go", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Truncated, outcome.Outcome);
        Assert.Equal(TruncationKind.Length, outcome.Truncation);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(2, ran());
        Assert.DoesNotContain(convo.Messages, m => m.Role == "tool" && m.ToolCallId == "r4");
    }

    [Fact]
    public async Task A_TURN_THAT_ANSWERS_INSIDE_ITS_TURNS_SENDS_NO_CLOSING_REQUEST()
    {
        var (loop, client, convo, _) = CappedAt3(1);
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(convo, "go", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Equal(2, client.Requests.Count);
        Assert.DoesNotContain(convo.Messages, m => m.Content is { } c && c.StartsWith("turn limit reached"));
    }

    [Fact]
    public async Task A_CANCEL_AT_THE_CAP_ANSWERS_EACH_CALL_CANCELLED_AND_SENDS_NO_CLOSING_REQUEST()
    {
        var (loop, client, convo, ran) = CappedAt3(2);
        using var cts = new CancellationTokenSource();
        //the hold is taken by the first turn that yields an event, so it is armed only when the cap round's request arrives
        client.OnRequest = () =>
        {
            if (client.Requests.Count == 3) client.HoldAfterFirstEvent = _ => { cts.Cancel(); return Task.CompletedTask; };
        };
        client.EnqueueTurn(new StreamEvent.ToolCallReady(new ToolCall("r3", "probe", "{}")));

        var outcome = await loop.RunTurnAsync(convo, "go", new RecordingObserver(), cts.Token);

        Assert.Equal(TurnOutcome.Cancelled, outcome.Outcome);
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal(2, ran());
        var answered = ResultOf(convo, "r3");
        Assert.Equal(LoopErrors.Cancelled, answered.Content);
        Assert.True(answered.IsError);
    }

    [Fact]
    public async Task NO_HOOK_FIRES_FOR_A_REFUSED_CALL()
    {
        var hooks = new HookBus();
        var (calls, results) = (0, 0);
        hooks.On(HookEvent.ToolCall, _ => { calls++; return Task.CompletedTask; });
        hooks.On(HookEvent.ToolResult, _ => { results++; return Task.CompletedTask; });
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, hooks, new TestToolContext(Path.GetTempPath()), "m", maxRounds: 1);
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"yo\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(new Conversation(null), "go", new RecordingObserver(), default);

        Assert.Equal((0, 0), (calls, results));
    }

    [Fact]
    public async Task MaxRounds_TurnThatFinishesWithTextBeforeCap_Completes()
    {
        //a turn that finishes with text before the cap completes, the cap only stops a turn still asking for tools
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", maxRounds: 2);
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"yo\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        var outcome = await loop.RunTurnAsync(new Conversation(null), "go", new RecordingObserver(), default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        Assert.Equal(2, client.Requests.Count);
    }

    //the elision tests drive the real client over the in-process fake server, so the assertion checks the JSON the server received

    private static string Chunk(string deltaJson, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private static Conversation ConvoWithBigPriorToolResult(string big) =>
        Load(new Conversation(null), new[]
        {
            new ChatMessage("user", "earlier"),
            new ChatMessage("assistant", null, new[] { new ToolCall("c1", "shell", "{}") }),
            new ChatMessage("tool", big, ToolCallId: "c1"),
        });

    private static Conversation Load(Conversation c, ChatMessage[] msgs) { c.Load(msgs); return c; }

    [Fact]
    public async Task Budget_ElidesOldestToolResult_InRequestOnly_AndWarnsOnce()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"ok\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 1000);

        var big = new string('x', 5000);
        var convo = ConvoWithBigPriorToolResult(big);
        var obs = new RecordingObserver();

        await loop.RunTurnAsync(convo, "now", obs, default);

        //exactly one elision warning must fire, with the exact message text.
        Assert.Equal(1, obs.Warnings.Count(w => w.Contains("elided")));
        Assert.Contains("context: elided 1 oldest results", obs.Warnings);
        //the request holds the stub in place of the full tool result
        var toolMsg = server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal(new string('x', 300) + "\n[elided: shell result, 5000 chars, the first 300 shown above — re-run if needed]", toolMsg.GetProperty("content").GetString());
        //the stored Conversation and the JSONL keep the full result
        Assert.Equal(big, convo.Messages.Single(m => m.Role == "tool").Content);
    }

    [Fact]
    public async Task Budget_ElisionWarning_FiresOncePerTurn_AcrossRoundTrips()
    {
        await using var server = new FakeOpenAiServer();
        //both round-trips re-elide the prior result, the warning still fires once
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"t1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"msg\\\":\\\"yo\\\"}\"}}]}"),
            Chunk("{}", "tool_calls"), "data: [DONE]\n\n",
        }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"done\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 1000);

        var big = new string('x', 5000);
        var convo = ConvoWithBigPriorToolResult(big);
        var obs = new RecordingObserver();

        var outcome = await loop.RunTurnAsync(convo, "now", obs, default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        //the echo result in the transcript proves both round-trips ran.
        Assert.Contains(convo.Messages, m => m.Role == "tool" && m.Content == "echo: yo");
        //the elision warning must fire exactly once for the whole turn.
        Assert.Equal(1, obs.Warnings.Count(w => w.Contains("elided")));
        //the second request must also send the elided prior result.
        Assert.Contains(server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray(), m =>
            m.GetProperty("role").GetString() == "tool" &&
            m.GetProperty("content").GetString() == new string('x', 300) + "\n[elided: shell result, 5000 chars, the first 300 shown above — re-run if needed]");
        //the stored Conversation and the JSONL keep the full prior result
        Assert.Equal(big, convo.Messages.First(m => m.Role == "tool").Content);
    }

    [Fact]
    public async Task Budget_StillOverWarning_FiresOncePerTurn_AcrossRoundTrips()
    {
        await using var server = new FakeOpenAiServer();
        //both round-trips stay over the window, the warning still fires once
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"t1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"msg\\\":\\\"yo\\\"}\"}}]}"),
            Chunk("{}", "tool_calls"), "data: [DONE]\n\n",
        }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"done\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 100);

        //the current user message is never elided, so it alone keeps every round-trip over the 100-token window
        var convo = new Conversation(null);
        var obs = new RecordingObserver();
        var outcome = await loop.RunTurnAsync(convo, new string('u', 4000), obs, default);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);
        //the echo result in the transcript proves both round-trips ran.
        Assert.Contains(convo.Messages, m => m.Role == "tool" && m.Content == "echo: yo");
        //the over-window warning must fire exactly once for the whole turn.
        Assert.Equal(1, obs.Warnings.Count(w => w.Contains("exceeds the window")));
    }

    [Fact]
    public async Task UpdateContextBudget_ShrinkingBudget_ElidesInRequestButNotConversation()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"ok\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"ok2\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        //a large budget fits the big prior tool result, the first turn sends it unstubbed
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 1_000_000);

        var big = new string('x', 5000);
        var convo = ConvoWithBigPriorToolResult(big);
        var obs = new RecordingObserver();

        await loop.RunTurnAsync(convo, "first", obs, default);
        //under the huge budget the big tool result goes out unstubbed.
        var firstToolMsg = server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal(big, firstToolMsg.GetProperty("content").GetString());

        //after the window shrinks, the next request must elide the same old tool result.
        loop.UpdateContextBudget(200);
        await loop.RunTurnAsync(convo, "second", obs, default);

        var secondToolMsg = server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray()
            .First(m => m.GetProperty("role").GetString() == "tool");
        Assert.Equal(new string('x', 300) + "\n[elided: shell result, 5000 chars, the first 300 shown above — re-run if needed]", secondToolMsg.GetProperty("content").GetString());
        //the stored conversation must keep the full result.
        Assert.Contains(convo.Messages, m => m.Role == "tool");
        Assert.Equal(big, convo.Messages.Single(m => m.Role == "tool").Content);
    }

    [Fact]
    public void UpdateContextBudget_Null_DisablesEnforcement()
    {
        var client = new FakeChatClient();
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(),
            new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 10);

        var exception = Record.Exception(() => loop.UpdateContextBudget(null));   //a null budget disables enforcement, the call must not throw

        Assert.Null(exception);
    }

    //maps a turn outcome to the string a headless -p caller reads on exit (tested without launching a process)

    [Fact]
    public void OutcomeString_CompletedWithLengthFinish_MapsToTruncatedLength()
    {
        //the hit-context-length signal on a -p exit is a length finish on an otherwise completed turn
        var r = new TurnResult(TurnOutcome.Completed, "length", null, 1, null);
        Assert.Equal("truncated_length", GattoApp.OutcomeString(r));
    }

    [Fact]
    public void OutcomeString_TruncatedStream_MapsToTruncatedStream()
    {
        var r = new TurnResult(TurnOutcome.Truncated, null, TruncationKind.Stream, 1, null);
        Assert.Equal("truncated_stream", GattoApp.OutcomeString(r));
    }

    [Fact]
    public void OutcomeString_TruncatedRoundCap_MapsToTruncatedLength()
    {
        //only run_agent hits the round cap, and that path sets TruncationKind.Length, which maps to truncated_length
        var r = new TurnResult(TurnOutcome.Truncated, null, TruncationKind.Length, 1, null);
        Assert.Equal("truncated_length", GattoApp.OutcomeString(r));
    }

    [Fact]
    public void OutcomeString_Cancelled_MapsToCancelled()
    {
        var r = new TurnResult(TurnOutcome.Cancelled, null, null, 1, null);
        Assert.Equal("cancelled", GattoApp.OutcomeString(r));
    }

    [Fact]
    public void OutcomeString_CompletedWithNullFinish_MapsToCompleted()
    {
        var r = new TurnResult(TurnOutcome.Completed, null, null, 1, null);
        Assert.Equal("completed", GattoApp.OutcomeString(r));
    }

    private static AgentLoop NewLoop(FakeChatClient client, ICompactionHandler? compaction = null,
        ContextUsageState? usageState = null, double? autoCompactAt = null, int? budgetTokens = null) =>
        new(client, new ToolRegistry(), new HookBus(), new TestToolContext(Path.GetTempPath()), "m",
            budgetTokens: budgetTokens, compaction: compaction, usageState: usageState, autoCompactAt: autoCompactAt);

    private sealed class FakeCompactionHandler(CompactionResult? result) : ICompactionHandler
    {
        public int Calls; public CompactionReason LastReason; public string? LastUserPrompt;
        public string? Failure { get; init; }
        public string? LastFailure => Failure;
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, string currentUserPrompt,
            ITurnObserver observer, CancellationToken ct)
        {
            Calls++; LastReason = reason; LastUserPrompt = currentUserPrompt;
            return Task.FromResult(result);
        }
    }

    //snapshot the observer's warnings when compaction starts, the notice must reach the observer before a wait of tens of minutes
    private sealed class NoticeCapturingHandler(CompactionResult? result) : ICompactionHandler
    {
        public int Calls;
        public List<string> WarningsAtEntry = new();
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, string currentUserPrompt,
            ITurnObserver observer, CancellationToken ct)
        {
            Calls++;
            if (observer is RecordingObserver ro) WarningsAtEntry = new List<string>(ro.Warnings);
            return Task.FromResult(result);
        }
    }

    //a failed proactive attempt must not consume the reactive rescue allowance (the handler answers first, then second)
    private sealed class SequencedHandler(CompactionResult? first, CompactionResult? second) : ICompactionHandler
    {
        public int Calls; public CompactionReason LastReason;
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, string currentUserPrompt,
            ITurnObserver observer, CancellationToken ct)
        {
            Calls++; LastReason = reason;
            return Task.FromResult(Calls == 1 ? first : second);
        }
    }

    [Fact]
    public async Task Overflow_WithHandler_CompactsAndRetriesOnce()
    {
        var handler = new FakeCompactionHandler(new CompactionResult(
            "compacted system", new[] { new ChatMessage("user", Compactor.BuildContinuationPrompt("original prompt")) }, null));
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", 69_716, 65_536));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler);
        var convo = new Conversation("s");

        var result = await loop.RunTurnAsync(convo, "original prompt", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(CompactionReason.Overflow, handler.LastReason);
        Assert.Equal("original prompt", handler.LastUserPrompt);
        Assert.Equal("compacted system", convo.Messages[0].Content);          //compaction must replace the stored conversation in place.
        Assert.Equal("done", convo.Messages[^1].Content);                     //the retry must run on the rebuilt conversation.
        Assert.Single(convo.Messages, m => m.Role == "user");                 //the rebuilt user message must be sent exactly once.
    }

    [Fact]
    public async Task SecondOverflowInSameTurn_Surfaces()
    {
        //a second overflow with no successful round in between surfaces, the rescue allowance only comes back after a round streams
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        client.EnqueueThrow(new GattoContextOverflowException("over again", null, null));
        var loop = NewLoop(client, compaction: handler);

        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(new Conversation("s"), "u", new RecordingObserver(), CancellationToken.None));
        Assert.Equal(1, handler.Calls);   //the loop must attempt a rescue only once without progress.
    }

    [Fact]
    public async Task MultipleReactiveRescues_AfterProgress_AllRescueAndComplete()
    {
        //a round that streams successfully gives the rescue back, a later overflow is rescued again
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over1", 70_000, 65_536));
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("id", "read_file", "{}")),
            new StreamEvent.Finished("stop", new Usage(20_000, 100)));
        client.EnqueueThrow(new GattoContextOverflowException("over2", 70_000, 65_536));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler);
        var convo = new Conversation("s");

        var result = await loop.RunTurnAsync(convo, "u", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(2, handler.Calls);                     //both overflows are rescued, the successful round in between gives the rescue back
        Assert.Equal("done", convo.Messages[^1].Content);
    }

    [Fact]
    public async Task Overflow_NoHandler_PropagatesUnchanged()   //with auto_compact: false the loop gets no handler
    {
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        var loop = NewLoop(client, compaction: null);
        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(new Conversation("s"), "u", new RecordingObserver(), CancellationToken.None));
    }

    [Fact]
    public async Task Overflow_HandlerFails_Surfaces_StateUntouched()
    {
        var handler = new FakeCompactionHandler(result: null);   //a null result models a failed compaction.
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        var loop = NewLoop(client, compaction: handler);
        var convo = new Conversation("old system");

        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(convo, "u", new RecordingObserver(), CancellationToken.None));
        Assert.Equal("old system", convo.Messages[0].Content);   //a failed compaction must leave the stored conversation untouched.
    }

    //cancels the turn's token source mid-rescue and returns null, so a cancel during compaction surfaces as OperationCanceledException
    private sealed class CancellingCompactionHandler(CancellationTokenSource cts) : ICompactionHandler
    {
        public int Calls;
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, string currentUserPrompt,
            ITurnObserver observer, CancellationToken ct)
        {
            Calls++;
            cts.Cancel();
            return Task.FromResult<CompactionResult?>(null);
        }
    }

    [Fact]
    public async Task Overflow_CancelledDuringRescue_ThrowsOperationCanceled_NotOverflow()
    {
        var cts = new CancellationTokenSource();
        var handler = new CancellingCompactionHandler(cts);
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        var loop = NewLoop(client, compaction: handler);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => loop.RunTurnAsync(new Conversation("s"), "u", new RecordingObserver(), cts.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Proactive_FiresAtRoundTop_WhenLastUsageOverThreshold()
    {
        //proactive compaction must fire at the top of the round, before the next request goes out.
        var usage = new ContextUsageState();
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(55_000, 200)));   //55k tokens exceed 80% of the 65_536 window.
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        var convo = new Conversation("s");

        var result = await loop.RunTurnAsync(convo, "explore", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(CompactionReason.Proactive, handler.LastReason);
        Assert.Null(usage.LastPromptTokens);        //the latch clears until fresh usage arrives, compaction cannot spin
        Assert.Single(convo.Messages, m => m.Role == "user");   //the rebuilt user message must be sent exactly once.
    }

    //a loop armed with nothing, as a subagent's is, still measures the server's count, elides on it and keeps the trim after the ratio falls
    [Fact]
    public async Task An_unarmed_loop_elides_on_the_server_count_and_keeps_the_trim()
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c2", "nosuch", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(5_000, 10)));   //far above the estimate, so the ratio is large
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c3", "nosuch", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(1, 10)));       //below the estimate, so the ratio falls back to 1
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, budgetTokens: 1_000);
        var convo = new Conversation("s");
        convo.Load(new[]
        {
            new ChatMessage("user", "old"),
            new ChatMessage("assistant", null, new[] { new ToolCall("c1", "shell", "{}") }),
            new ChatMessage("tool", new string('a', 3_000), ToolCallId: "c1"),
            new ChatMessage("assistant", "ok"),
        });

        await loop.RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);

        string? Old(int request) => client.Requests[request].Messages[3].Content;
        Assert.Equal(new string('a', 3_000), Old(0));   //about 760 estimated against a limit of 900, the first request goes whole
        Assert.Contains("[elided: shell result, 3000 chars", Old(1));
        Assert.Contains("[elided: shell result, 3000 chars", Old(2));
    }

    //a loaded conversation of shell rounds with 300-char results, about 75 tokens a round, ending on a plain answer
    private static Conversation Grown(int rounds)
    {
        var list = new List<ChatMessage> { new("user", "old") };
        for (var i = 0; i < rounds; i++)
        {
            list.Add(new ChatMessage("assistant", null, new[] { new ToolCall($"c{i}", "shell", "{}") }));
            list.Add(new ChatMessage("tool", new string('a', 300), ToolCallId: $"c{i}"));
        }
        list.Add(new ChatMessage("assistant", "ok"));
        var convo = new Conversation("s");
        convo.Load(list);
        return convo;
    }

    private static ContextUsageState ReadAt(Conversation convo, double ratio)
    {
        var usage = new ContextUsageState();
        var estimate = ContextBudget.Estimate(convo.Messages);
        usage.Record((int)(estimate * ratio), estimate, convo.Count);
        return usage;
    }

    //while auto-compaction is armed nothing is cut, a session over the elision line sends its results whole
    [Fact]
    public async Task An_armed_loop_sends_the_conversation_uncut_past_the_elision_line()
    {
        var convo = Grown(12);   //about 91% of 1000
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: new FakeCompactionHandler(null), usageState: ReadAt(convo, 1.0),
            autoCompactAt: 0.99, budgetTokens: 1_000);

        await loop.RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);

        Assert.DoesNotContain(client.Requests[0].Messages, m => m.Content?.StartsWith("[elided:") == true);
    }

    //the trigger reads the uncut conversation, so a threshold above the elision line still compacts
    [Fact]
    public async Task An_armed_loop_compacts_on_the_uncut_count()
    {
        var convo = Grown(13);   //about 98% of 1000, a cut copy would read under 90%
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: ReadAt(convo, 1.0), autoCompactAt: 0.95, budgetTokens: 1_000);

        await loop.RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(1, handler.Calls);
    }

    //an armed loop keeps what an earlier request cut, so the prefix the server holds survives, and cuts nothing new
    [Fact]
    public async Task An_armed_loop_recuts_below_a_stored_frontier_and_nothing_beyond()
    {
        var convo = Grown(12);   //0 system, 1 old, then an assistant and a tool per round: tools at 3, 5, 7 and on
        var usage = ReadAt(convo, 1.0);
        usage.Seed(6, 1.0);
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: new FakeCompactionHandler(null), usageState: usage, autoCompactAt: 0.99, budgetTokens: 1_000);

        await loop.RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);

        var sent = client.Requests[0].Messages;
        Assert.StartsWith("[elided:", sent[3].Content);
        Assert.StartsWith("[elided:", sent[5].Content);
        Assert.Equal(new string('a', 300), sent[7].Content);
    }

    //the elision state rides the session file, so the first request after a resume repeats the cut prefix of the last one before it
    [Fact]
    public async Task A_resumed_session_shapes_its_first_request_as_the_last_one_was_shaped()
    {
        var convo = Grown(13);
        var before = new FakeChatClient();
        before.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        //the server counts 1.3 tokens for each estimated one, so this session cuts more than a ratio of 1 would
        await NewLoop(before, usageState: ReadAt(convo, 1.3), budgetTokens: 1_000)
            .RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);
        var last = before.Requests[^1].Messages;

        var lines = convo.Messages.Select(m => Gatto.Core.Session.SessionStore.ChatJson(m)).ToList();
        var restored = lines.Select(l => Gatto.Core.Session.SessionStore.ParseChatElement(JsonDocument.Parse(l).RootElement)).ToList();
        var resumed = new Conversation("s");
        resumed.Load(restored.Where(m => m.Role != "system"));
        var usage = new ContextUsageState();
        usage.SeedFrom(resumed.Messages);
        var frontier = usage.ElidedThrough;
        Assert.True(frontier > 0, "the session before the resume cut nothing, so the test proves nothing");

        var after = new FakeChatClient();
        after.EnqueueTurn(new StreamEvent.TextDelta("again"), new StreamEvent.Finished("stop", null));
        await NewLoop(after, usageState: usage, budgetTokens: 1_000)
            .RunTurnAsync(resumed, "more", new RecordingObserver(), CancellationToken.None);
        var first = after.Requests[0].Messages;

        //what the server receives of each message, the record's own timestamp never goes out
        static string Wire(ChatMessage m) =>
            $"{m.Role}|{m.Content}|{m.ToolCallId}|{string.Join(";", m.ToolCalls?.Select(c => c.Id + c.Name + c.ArgumentsJson) ?? [])}";
        for (var i = 0; i < frontier; i++)
            Assert.Equal(Wire(last[i]), Wire(first[i]));
    }

    //a reply cut short keeps the cut its request went out with, so a resume after it re-cuts what the server last read
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_whose_last_reply_was_cut_short_resumes_at_its_frontier(bool cancel)
    {
        var convo = Grown(13);
        var live = ReadAt(convo, 1.3);
        using var stop = new CancellationTokenSource();
        var client = new FakeChatClient();
        if (cancel)
        {
            client.EnqueueTurn(new StreamEvent.TextDelta("half"), new StreamEvent.TextDelta(" more"));
            client.HoldAfterFirstEvent = _ => { stop.Cancel(); return Task.CompletedTask; };
        }
        else client.EnqueueTurn(new StreamEvent.TextDelta("half"), new StreamEvent.Truncated());

        var result = await NewLoop(client, usageState: live, budgetTokens: 1_000).RunTurnAsync(convo, "next", new RecordingObserver(), stop.Token);
        Assert.Equal(cancel ? TurnOutcome.Cancelled : TurnOutcome.Truncated, result.Outcome);
        Assert.True(live.ElidedThrough > 0, "the request cut nothing, so the test proves nothing");

        var json = Gatto.Core.Session.SessionStore.ChatJson(convo.Messages[^1]);
        var record = Gatto.Core.Session.SessionStore.ParseChatElement(JsonDocument.Parse(json).RootElement);
        Assert.Equal("half" + TurnLines.TruncatedMark, record.Content);
        var resumed = new ContextUsageState();
        resumed.SeedFrom([.. convo.Messages.SkipLast(1), record]);

        Assert.Equal(live.ElidedThrough, resumed.ElidedThrough);
    }

    //an 8,000-char result the server reads at about twice the estimate, so the count and the estimate by the ratio decide apart
    private static Conversation TwiceCounted()
    {
        var convo = new Conversation("sys");
        convo.Load([new ChatMessage("user", "old"), new ChatMessage("assistant", null, [new ToolCall("c1", "shell", "{}")]),
            new ChatMessage("tool", new string('a', 8000), ToolCallId: "c1"), new ChatMessage("assistant", "ok")]);
        return convo;
    }

    private static AgentLoop ReadingLoop(FakeChatClient client, ToolRegistry tools, ContextUsageState usage, int budget) =>
        new(client, tools, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", budgetTokens: budget, usageState: usage);

    //the count decides only on the head its reading was taken with and with no picture since, else the request falls back to the estimate by the ratio
    [Theory]
    [InlineData("same", 6_000, false)]
    [InlineData("system", 6_000, true)]
    [InlineData("tools", 6_000, true)]
    [InlineData("picture", 7_500, true)]
    public async Task THE_COUNT_DECIDES_ONLY_ON_THE_HEAD_ITS_READING_WAS_TAKEN_WITH(string change, int budget, bool cut)
    {
        var convo = TwiceCounted();
        var tools = new ToolRegistry();
        tools.Register(new PromptingTool("plain", prompted: false));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", new Usage(4_000, 10)));   //about 1.97 for each estimated token
        client.EnqueueTurn(new StreamEvent.TextDelta("again"), new StreamEvent.Finished("stop", null));
        var loop = ReadingLoop(client, tools, new ContextUsageState(), budget);

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), CancellationToken.None);
        if (change == "system") convo.ReplaceSystem("sys two", null);
        if (change == "tools") tools.Register(new PromptingTool("extra", prompted: false));
        if (change == "picture") await loop.RunTurnAsync(convo, "look", new RecordingObserver(), CancellationToken.None, images: [new ImageRef(@"C:\proj\a.png", 70, "a.png", "image/png")]);
        else await loop.RunTurnAsync(convo, new string('q', 4_000), new RecordingObserver(), CancellationToken.None);

        Assert.Equal(cut, client.Requests[1].Messages[3].Content!.Contains("[elided: shell result, 8000 chars", StringComparison.Ordinal));
    }

    //a request that cut and gave no reading leaves the reading at the old frontier. the next request falls back, since that count holds the cut results whole
    [Fact]
    public async Task A_CUT_WITH_NO_READING_IS_FOLLOWED_BY_A_FALLBACK_AND_NO_SECOND_CUT()
    {
        var convo = new Conversation("sys");
        List<ChatMessage> old = [new("user", "old")];
        for (var i = 0; i < 6; i++)
        {
            old.Add(new ChatMessage("assistant", null, [new ToolCall($"c{i}", "shell", "{}")]));
            old.Add(new ChatMessage("tool", new string('a', 1000), ToolCallId: $"c{i}"));
        }
        old.Add(new ChatMessage("assistant", "ok"));
        convo.Load(old);   //tools at 3, 5 and on to 13
        var tools = new ToolRegistry();
        tools.Register(new PromptingTool("plain", prompted: false));
        var usage = new ContextUsageState();
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", new Usage(3_000, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("half"), new StreamEvent.TextDelta(" more"));
        client.EnqueueTurn(new StreamEvent.TextDelta("again"), new StreamEvent.Finished("stop", null));
        var loop = ReadingLoop(client, tools, usage, 3_600);
        using var stop = new CancellationTokenSource();

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), CancellationToken.None);
        client.HoldAfterFirstEvent = _ => { stop.Cancel(); return Task.CompletedTask; };
        var cancelled = await loop.RunTurnAsync(convo, new string('q', 1_200), new RecordingObserver(), stop.Token);
        var cutTo = usage.ElidedThrough;
        await loop.RunTurnAsync(convo, "again", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(TurnOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal(12, cutTo);   //the count of 3,301 against the 3,240 line cut five results
        Assert.Equal(12, usage.ElidedThrough);
        Assert.Equal(new string('a', 1000), client.Requests[2].Messages[13].Content);
    }

    //the status line and the context screen read the same cut request, the one the server counted
    [Fact]
    public async Task AFTER_A_CUT_THE_STATUS_FIGURE_AND_THE_CONTEXT_TOTAL_READ_THE_SAME_REQUEST()
    {
        var convo = new Conversation("sys");
        List<ChatMessage> old = [new("user", "old")];
        for (var i = 0; i < 6; i++)
        {
            old.Add(new ChatMessage("assistant", null, [new ToolCall($"c{i}", "shell", "{}")]));
            old.Add(new ChatMessage("tool", new string('a', 1000), ToolCallId: $"c{i}"));
        }
        old.Add(new ChatMessage("assistant", "ok"));
        convo.Load(old);
        var tools = new ToolRegistry();
        tools.Register(new PromptingTool("plain", prompted: false));
        var usage = new ContextUsageState();
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", new Usage(3_000, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("cut and counted"), new StreamEvent.Finished("stop", new Usage(2_100, 10)));
        var loop = ReadingLoop(client, tools, usage, 3_600);

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), CancellationToken.None);
        await loop.RunTurnAsync(convo, new string('q', 1_200), new RecordingObserver(), CancellationToken.None);

        Assert.True(usage.ElidedThrough > 0, "the request cut nothing, so the test proves nothing");
        var status = ContextBudget.UsedTokens(convo.MessagesSnapshot(), usage);
        var screen = await ContextCount.BuildAsync(new ContextInputs("m", "sys", [], [], [], loop.RequestShape, 3_600, null,
            usage.Ratio, usage.LastPromptTokens, null), counter: null, CancellationToken.None);
        Assert.Equal(2_100, screen.Total);
        Assert.InRange(status!.Value, 2_100, 2_100 + 20);   //the reply since is the only thing the status adds
        Assert.True(ContextBudget.Estimate(convo.Messages) * usage.Ratio > status.Value + 500, "the uncut conversation must read far above both");
    }

    //a message only changes by being cut, and a cut result does not come back whole
    [Fact]
    public async Task ACROSS_REQUESTS_A_MESSAGE_ONLY_EVER_CHANGES_BY_BEING_CUT()
    {
        var convo = new Conversation("sys");
        List<ChatMessage> old = [new("user", "old")];
        for (var i = 0; i < 6; i++)
        {
            old.Add(new ChatMessage("assistant", null, [new ToolCall($"c{i}", "shell", "{}")]));
            old.Add(new ChatMessage("tool", new string((char)('a' + i), 1000), ToolCallId: $"c{i}"));
        }
        old.Add(new ChatMessage("assistant", "ok"));
        convo.Load(old);
        var tools = new ToolRegistry();
        tools.Register(new PromptingTool("plain", prompted: false));
        var usage = new ContextUsageState();
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("one"), new StreamEvent.Finished("stop", new Usage(3_000, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("two"), new StreamEvent.Finished("stop", new Usage(2_100, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("three"), new StreamEvent.Finished("stop", new Usage(2_300, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("four"), new StreamEvent.Finished("stop", new Usage(2_500, 10)));
        var loop = ReadingLoop(client, tools, usage, 3_600);

        await loop.RunTurnAsync(convo, "go", new RecordingObserver(), CancellationToken.None);
        foreach (var size in new[] { 1_200, 600, 600 })
            await loop.RunTurnAsync(convo, new string('q', size), new RecordingObserver(), CancellationToken.None);

        var cuts = 0;
        for (var r = 1; r < client.Requests.Count; r++)
        {
            var earlier = client.Requests[r - 1].Messages;
            var later = client.Requests[r].Messages;
            //an uncut request holds the live list, which has grown since, so only the messages both hold are compared
            for (var i = 0; i < Math.Min(earlier.Count, later.Count); i++)
            {
                if (earlier[i] == later[i]) continue;
                Assert.True(later[i].Content!.Contains("[elided:", StringComparison.Ordinal) && !earlier[i].Content!.Contains("[elided:", StringComparison.Ordinal),
                    $"request {r}, message {i} moved without being cut: {earlier[i].Content} became {later[i].Content}");
                cuts++;
            }
        }
        Assert.True(cuts > 0, "no request cut a result, so the test proves nothing about a cut");
    }

    //a server that reads every request at one fixed ratio of the estimate, so the count is exact and a cut lands under the lower line
    private sealed class RatioServer(double ratio, int rounds, string tool) : IChatClient
    {
        public List<ChatRequest> Requests { get; } = [];
        public List<int> Prompts { get; } = [];

        public async IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            var prompt = (int)((ContextBudget.Estimate(request.Messages) + ContextBudget.EstimateTools(request.Tools ?? [])) * ratio);
            Prompts.Add(prompt);
            if (Requests.Count <= rounds) yield return new StreamEvent.ToolCallReady(new ToolCall($"p{Requests.Count}", tool, "{}"));
            else yield return new StreamEvent.TextDelta("done");
            yield return new StreamEvent.Finished(Requests.Count <= rounds ? "tool_calls" : "stop", new Usage(prompt, 10));
            await Task.CompletedTask;
        }
    }

    //on a server whose count is the estimate times one ratio, a cut goes to 60% and the next waits for 30% of the window to grow. another server makes the savings an estimate
    [Fact]
    public async Task ON_A_FIXED_RATIO_SERVER_THE_FRONTIER_MOVES_ONCE_FOR_EACH_30_PERCENT()
    {
        var server = new RatioServer(1.5, rounds: 90, tool: "pad");
        var tools = new ToolRegistry();
        tools.Register(new PromptingTool("pad", prompted: false, text: new string('p', 2400)));   //600 estimated, 900 counted, each round
        var loop = new AgentLoop(server, tools, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 30_000);

        await loop.RunTurnAsync(new Conversation("sys"), "go", new RecordingObserver(), CancellationToken.None);

        var frontiers = server.Requests.Select(r => r.Messages.ToList().FindLastIndex(m => m.Content?.Contains("[elided:", StringComparison.Ordinal) == true)).ToList();
        var moves = Enumerable.Range(1, frontiers.Count - 1).Where(i => frontiers[i] != frontiers[i - 1]).ToList();
        Assert.True(moves.Count >= 2, $"the frontier moved {moves.Count} times, too few to measure a gap");
        Assert.All(moves.Zip(moves.Skip(1)), gap => Assert.True(gap.Second - gap.First >= 9, $"the frontier moved at requests {gap.First} and {gap.Second}"));
        Assert.All(moves, at => Assert.InRange(server.Prompts[at], 17_000, 18_000));   //each cut lands under the 18,000 line by less than one result's 757, so the savings went by the learned 1.5
    }

    //the count is the footer's figure when the request list is the conversation, and it is withheld when the reading does not describe the request
    [Fact]
    public void THE_COUNT_IS_THE_FOOTERS_FIGURE_AND_IS_WITHHELD_WHEN_THE_READING_DOES_NOT_DESCRIBE_THE_REQUEST()
    {
        List<ChatMessage> messages = [new("system", "sys"), new("user", "go")];
        var usage = new ContextUsageState();
        usage.Record(1_000, 900, messages.Count);
        messages.Add(new ChatMessage("assistant", new string('r', 4_000)));

        Assert.Equal(ContextBudget.UsedTokens(messages, usage), AgentLoop.CountFor(messages, usage, 25, 25, "sys"));
        Assert.Equal(2_000, AgentLoop.CountFor(messages, usage, 25, 25, "sys"));
        Assert.Null(AgentLoop.CountFor(messages, usage, 25, 26, "sys"));
        Assert.Null(AgentLoop.CountFor(messages, usage, 25, 25, "another"));
        Assert.Null(AgentLoop.CountFor(messages, new ContextUsageState(), 25, 25, "sys"));
        Assert.Null(AgentLoop.CountFor([.. messages, new ChatMessage("user", "look", Images: [new ImageRef(@"C:\proj\a.png", 70, "a.png", "image/png")])], usage, 25, 25, "sys"));
        usage.NoteElided(1);
        Assert.Null(AgentLoop.CountFor(messages, usage, 25, 25, "sys"));
    }

    private sealed class WideTool : ITool
    {
        public string Name => "wide";
        public string Description => new('d', 8_000);
        public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct) => Task.FromResult(new ToolResult("ok"));
    }

    //the tool definitions are a fixed cost on every request, counted in the estimate the ratio is not inflated by them
    [Fact]
    public async Task The_ratio_counts_the_tool_definitions()
    {
        var tools = new ToolRegistry();
        tools.Register(new WideTool());
        var usage = new ContextUsageState();
        var client = new FakeChatClient();
        var user = new string('u', 400);
        var asked = ContextBudget.Estimate([new ChatMessage("system", "s"), new ChatMessage("user", user)]) + ContextBudget.EstimateTools(tools.Specs());
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", new Usage(asked * 2, 10)));
        var loop = new AgentLoop(client, tools, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", budgetTokens: 65_536, usageState: usage);

        await loop.RunTurnAsync(new Conversation("s"), user, new RecordingObserver(), CancellationToken.None);

        Assert.InRange(usage.Ratio, 1.9, 2.1);   //about 21 when the 2,000 tokens of definitions count as message density
    }

    //with compaction armed it decides on the uncut conversation and nothing is cut, where elision used to go first and keep compaction waiting
    [Fact]
    public async Task An_armed_compaction_runs_where_elision_used_to_go_first()
    {
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c2", "nosuch", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(950, 10)));   //95 percent of the window, over the 90 percent threshold
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: new ContextUsageState(), autoCompactAt: 0.9, budgetTokens: 1_000);
        var convo = new Conversation("s");
        convo.Load(new[]
        {
            new ChatMessage("user", "old"),
            new ChatMessage("assistant", null, new[] { new ToolCall("c1", "shell", "{}") }),
            new ChatMessage("tool", new string('a', 3_000), ToolCallId: "c1"),
            new ChatMessage("assistant", "ok"),
        });

        await loop.RunTurnAsync(convo, "next", new RecordingObserver(), CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain(client.Requests.SelectMany(r => r.Messages), m => m.Content?.StartsWith("[elided:") == true);
    }

    [Fact]
    public async Task Proactive_DoesNotFire_WithoutRecordedUsage()
    {
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: new ContextUsageState(), autoCompactAt: 0.8, budgetTokens: 65_536);
        await loop.RunTurnAsync(new Conversation("s"), "hi", new RecordingObserver(), CancellationToken.None);
        Assert.Equal(0, handler.Calls);             //with no recorded usage reading, proactive compaction must not fire.
    }

    [Fact]
    public async Task Proactive_UnderThreshold_DoesNotFire()
    {
        var usage = new ContextUsageState();
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(20_000, 200)));   //20k tokens stay under the 80% threshold.
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        await loop.RunTurnAsync(new Conversation("s"), "hi", new RecordingObserver(), CancellationToken.None);
        Assert.Equal(0, handler.Calls);
    }

    //a head of 8,000 chars the server counted at 1.4 times the estimate, then whole results it has not seen
    private static (Conversation Convo, ContextUsageState Usage) HeadThenUnseen(int unseen, bool withGrowthPair)
    {
        var convo = new Conversation(new string('s', 8_000));
        var usage = new ContextUsageState();
        usage.Record(promptTokens: 2_800, estimateAtRequest: 2_000, messageCount: 1);
        convo.AddUser("read them");
        if (withGrowthPair)
        {
            convo.AddAssistant("", new[] { new ToolCall("g0", "read_file", "{}") });
            convo.AddToolResult("g0", new ToolResult(new string('w', 16_000)));
            var estimate = 2_000 + ContextBudget.Estimate(convo.Messages.Skip(1));
            usage.Record(2_800 + (int)(0.9 * (estimate - 2_000)), estimate, convo.Count, comparable: true);
        }
        for (var i = 0; i < unseen; i++)
        {
            convo.AddAssistant("", new[] { new ToolCall($"c{i}", "read_file", "{}") });
            convo.AddToolResult($"c{i}", new ToolResult(new string('w', 16_000)));
        }
        return (convo, usage);
    }

    //the lab's shape: the head's ratio would have counted five unseen results past 90 percent, the server's count plus their estimate leaves them near 70
    [Fact]
    public async Task Proactive_does_not_scale_unseen_results_by_the_heads_ratio()
    {
        var (convo, usage) = HeadThenUnseen(unseen: 5, withGrowthPair: false);
        Assert.True(ContextBudget.Counts(convo.Messages, 0, usage.Ratio) >= 0.9 * 32_768, "fixture");
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var observer = new RecordingObserver();
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.9, budgetTokens: 32_768);

        await loop.RunTurnAsync(convo, "go", observer, CancellationToken.None);

        Assert.Equal(0, handler.Calls);
        Assert.DoesNotContain(observer.Warnings, w => w.Contains("auto-compacting", StringComparison.Ordinal));
    }

    //with 0.9 learned from a pair, six unseen results stay under 90 percent and seven cross it, where the whole-conversation ratio crossed it at six
    [Theory]
    [InlineData(6, null)]
    [InlineData(7, "auto-compacting at 96%")]
    public async Task Proactive_fires_at_the_server_count_plus_the_growth_since(int unseen, string? line)
    {
        var (convo, usage) = HeadThenUnseen(unseen, withGrowthPair: true);
        Assert.Equal(0.9, usage.GrowthRatio, precision: 3);
        Assert.True(ContextBudget.Counts(convo.Messages, 0, usage.Ratio) >= 0.9 * 32_768, "fixture");
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var observer = new RecordingObserver();
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.9, budgetTokens: 32_768);

        await loop.RunTurnAsync(convo, "go", observer, CancellationToken.None);

        Assert.Equal(line is null ? 0 : 1, handler.Calls);
        if (line is not null) Assert.Contains(observer.Warnings, w => w.StartsWith(line, StringComparison.Ordinal));
    }

    //a frontier means the server counted a cut copy, so the trigger keeps the whole-conversation estimate and its figure
    [Fact]
    public async Task Proactive_with_a_frontier_counts_as_before()
    {
        var (convo, usage) = HeadThenUnseen(unseen: 5, withGrowthPair: false);
        usage.NoteElided(1);
        var expected = (int)ContextBudget.Counts([.. convo.Messages, new ChatMessage("user", "go")], 0, usage.Ratio);
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var observer = new RecordingObserver();
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.9, budgetTokens: 32_768);

        await loop.RunTurnAsync(convo, "go", observer, CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.Contains(observer.Warnings, w => w.StartsWith($"auto-compacting at {(int)Math.Round(100.0 * expected / 32_768)}%", StringComparison.Ordinal));
    }

    //a pair teaches growth only from conversation text, so a picture in what was added or a changed tool list withholds it
    [Theory]
    [InlineData(false, 100, true)]
    [InlineData(true, 100, false)]
    [InlineData(false, 140, false)]
    public void A_reading_is_comparable_only_over_text_and_the_same_tools(bool picture, int overhead, bool comparable)
    {
        var request = new List<ChatMessage> { new("system", "s"), new("user", "go"),
            picture ? new ChatMessage("user", "[image]", Images: [new ImageRef("p.png", 10, "aa", "image/png")]) : new ChatMessage("tool", "text") };
        Assert.Equal(comparable, AgentLoop.ComparableReading(request, previousCount: 2, sameFrontier: true, overhead, previousOverhead: 100));
    }

    [Fact]
    public void A_moved_frontier_or_no_earlier_reading_is_not_comparable_and_an_old_picture_does_not_count()
    {
        var request = new List<ChatMessage> { new("system", "s"), new("user", "[image]", Images: [new ImageRef("p.png", 10, "aa", "image/png")]), new("tool", "text") };
        Assert.False(AgentLoop.ComparableReading(request, previousCount: 2, sameFrontier: false, 100, 100));
        Assert.False(AgentLoop.ComparableReading(request, previousCount: 2, sameFrontier: true, 100, previousOverhead: null));
        Assert.True(AgentLoop.ComparableReading(request, previousCount: 2, sameFrontier: true, 100, 100));
    }

    private sealed class LongTextTool(ToolRegistry? registerInto = null) : ITool
    {
        public string Name => "long_text";
        public string Description => "returns prose";
        public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        {
            registerInto?.Register(new EchoTool());   //the tool list changes between the two requests, as a /role swap changes it
            return Task.FromResult(new ToolResult(new string('w', 8_000)));
        }
    }

    //two finished requests of one turn teach the growth ratio, and a tool list that changed between them teaches nothing
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_loop_learns_growth_from_two_readings_unless_the_tool_list_changed(bool swap)
    {
        var reg = new ToolRegistry();
        reg.Register(new LongTextTool(swap ? reg : null));
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.ToolCallReady(new ToolCall("c1", "long_text", "{}")), new StreamEvent.Finished("tool_calls", new Usage(3_000, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", new Usage(3_000 + 1_800, 10)));
        var usage = new ContextUsageState();
        var loop = new AgentLoop(client, reg, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", usageState: usage);

        await loop.RunTurnAsync(new Conversation("s"), "go", new RecordingObserver(), CancellationToken.None);

        if (swap) Assert.Equal(1.0, usage.GrowthRatio);
        else Assert.Equal(0.9, usage.GrowthRatio, precision: 2);
    }

    [Fact]
    public async Task Proactive_FailedAttempt_OncePerTurn_AndKeepsGoing()
    {
        var usage = new ContextUsageState();
        var handler = new FakeCompactionHandler(result: null);                          //a null result models a compaction that always fails.
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(55_000, 200)));
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c2", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(56_000, 200)));   //56k tokens still exceed the threshold.
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        var observer = new RecordingObserver();

        var outcome = await loop.RunTurnAsync(new Conversation("s"), "hi", observer, CancellationToken.None);

        Assert.Equal(TurnOutcome.Completed, outcome.Outcome);                                  //a failed proactive compaction must not abort the turn.
        Assert.Equal(1, handler.Calls);                                                 //the latch must stop a second attempt after one failure.
        Assert.Contains(observer.Warnings, w => w.Contains("auto-compact failed"));
    }

    //after a failed auto-compaction an overflow is not rescued by another one, it surfaces and /compact is the user's
    [Fact]
    public async Task Proactive_Failed_then_an_overflow_surfaces_without_a_second_compaction()
    {
        var usage = new ContextUsageState();
        var handler = new SequencedHandler(first: null,
            second: new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(55_000, 200)));
        client.EnqueueThrow(new GattoContextOverflowException("over", 70_000, 65_536));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);

        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(new Conversation("s"), "hi", new RecordingObserver(), CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    //a failed auto-compaction stays off for the session: the next turn over the threshold sends without trying again
    [Fact]
    public async Task A_failed_auto_compaction_is_not_tried_again_in_the_session()
    {
        var usage = new ContextUsageState();
        var handler = new FakeCompactionHandler(result: null) { Failure = "the summary was cut at the output limit" };
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(55_000, 200)));
        client.EnqueueTurn(new StreamEvent.TextDelta("one"), new StreamEvent.Finished("stop", new Usage(56_000, 10)));
        client.EnqueueTurn(new StreamEvent.TextDelta("two"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        var convo = new Conversation("s");
        var observer = new RecordingObserver();

        await loop.RunTurnAsync(convo, "first", observer, CancellationToken.None);
        var second = await loop.RunTurnAsync(convo, "second", observer, CancellationToken.None);

        Assert.Equal(TurnOutcome.Completed, second.Outcome);
        Assert.Equal(1, handler.Calls);
        Assert.Null(loop.ArmedAutoCompactAt);
        var line = Assert.Single(observer.Warnings, w => w.Contains("auto-compact failed"));
        Assert.Contains("the summary was cut at the output limit", line);
        Assert.Contains("/compact", line);

        loop.ResetAutoCompact();
        Assert.Equal(0.8, loop.ArmedAutoCompactAt);
    }

    //a failed overflow rescue stays off too: the next overflow surfaces without calling the handler
    [Fact]
    public async Task A_failed_overflow_rescue_is_not_tried_again_in_the_session()
    {
        var handler = new FakeCompactionHandler(result: null);
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        client.EnqueueThrow(new GattoContextOverflowException("over again", null, null));
        var loop = NewLoop(client, compaction: handler);
        var convo = new Conversation("s");

        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(convo, "u", new RecordingObserver(), CancellationToken.None));
        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(convo, "u2", new RecordingObserver(), CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    //a compaction the user stopped stays off for the session like a failed one
    [Fact]
    public async Task A_stopped_auto_compaction_is_not_tried_again_in_the_session()
    {
        var cts = new CancellationTokenSource();
        var handler = new CancellingCompactionHandler(cts);
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        client.EnqueueThrow(new GattoContextOverflowException("over again", null, null));
        var loop = NewLoop(client, compaction: handler);
        var convo = new Conversation("s");

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => loop.RunTurnAsync(convo, "u", new RecordingObserver(), cts.Token));
        await Assert.ThrowsAsync<GattoContextOverflowException>(
            () => loop.RunTurnAsync(convo, "u2", new RecordingObserver(), CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task LargeToolResult_TriggersNextRoundCheckpoint()
    {
        //a huge run_agent result only crosses the threshold at the next usage reading, which fires the compaction
        var usage = new ContextUsageState();
        var handler = new FakeCompactionHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "run_agent", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(10_000, 500)));
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c2", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(60_000, 200)));   //the large tool result pushed usage past the threshold.
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        await loop.RunTurnAsync(new Conversation("s"), "delegate", new RecordingObserver(), CancellationToken.None);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(CompactionReason.Proactive, handler.LastReason);
    }

    [Fact]
    public async Task Proactive_compaction_announces_itself_before_it_starts()
    {
        var usage = new ContextUsageState();
        var handler = new NoticeCapturingHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "read_file", "{}")),
            new StreamEvent.Finished("tool_calls", new Usage(55_000, 200)));   //55k tokens exceed 80% of the 65_536 window.
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, usageState: usage, autoCompactAt: 0.8, budgetTokens: 65_536);
        var obs = new RecordingObserver();

        await loop.RunTurnAsync(new Conversation("s"), "explore", obs, CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        //the notice must reach the user before the summarize call begins (the order is the contract)
        Assert.Contains(handler.WarningsAtEntry, w => w.Contains("auto-compacting"));
        Assert.Contains(obs.Warnings, w => w.Contains("auto-compacted at"));   //the completion line must still fire after the start notice.
    }

    [Fact]
    public async Task Reactive_rescue_announces_itself_before_it_starts()
    {
        var handler = new NoticeCapturingHandler(new CompactionResult("s2", new[] { new ChatMessage("user", "u") }, null));
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoContextOverflowException("over", 69_716, 65_536));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var loop = NewLoop(client, compaction: handler, budgetTokens: 65_536);
        var obs = new RecordingObserver();

        await loop.RunTurnAsync(new Conversation("s"), "hi", obs, CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.Contains(handler.WarningsAtEntry, w => w.Contains("context overflowed"));
    }

    [Fact]
    public async Task Poisoned_deltas_split_across_chunks_are_stripped_from_the_record()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("<|tool_"),             //a control token split across deltas must still be stripped.
            new StreamEvent.TextDelta("call_begin|>real answer"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        var last = convo.Messages[^1];
        Assert.Equal("real answer", last.Content);
        Assert.Equal(1, last.Stripped);
        Assert.Equal("real answer", obs.Text);                //the screen gets the stripped stream, not the raw one
        Assert.Contains("removed a stray <|tool_call_begin|> from m's reply", obs.Warnings);
    }

    [Fact]
    public async Task A_partial_token_ending_the_stream_reaches_the_observer_as_text()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("answer <thi"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal("answer <thi", obs.Text);
        Assert.Equal("answer <thi", convo.Messages[^1].Content);
    }

    [Fact]
    public async Task A_token_completed_by_the_last_delta_never_reaches_the_observer()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("answer </thi"),
            new StreamEvent.TextDelta("nk>"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal("answer ", obs.Text);
    }

    [Fact]
    public async Task A_dropped_stream_flushes_the_held_tail_before_the_turn_ends()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("answer <|tool"), new StreamEvent.Truncated());

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal("answer <|tool", obs.Text);
    }

    [Fact]
    public async Task Reasoning_reaches_the_observer_stripped_and_the_notice_names_that_channel()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.ReasoningDelta("<think>plan"),
            new StreamEvent.TextDelta("answer"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal("plan", obs.Reasoning);
        Assert.Contains("removed a stray <think> from m's reasoning", obs.Warnings);
    }

    [Fact]
    public async Task Tokens_in_both_channels_are_counted_together_and_each_named_once()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.ReasoningDelta("<think>plan</think>"),
            new StreamEvent.TextDelta("answer</think>"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Contains("removed 3 stray template tags from m's reply and reasoning: </think>, <think>", obs.Warnings);
    }

    [Fact]
    public async Task All_pollution_no_calls_records_nothing_and_does_not_wedge()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("<|tool_calls_section_end|>"),
            new StreamEvent.Finished("stop", null));
        var before = convo.Count;

        var result = await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        //a record with neither content nor tool_calls breaks every later replay. the count alone can't catch it, the user message adds one
        Assert.DoesNotContain(convo.Messages, m => m.Role == "assistant");
        Assert.Equal(before + 1, convo.Count);
        Assert.Contains(obs.Warnings, w => w.Contains("empty turn"));
    }

    [Fact]
    public async Task All_pollution_with_tool_calls_keeps_the_record()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.TextDelta("<|tool_call_begin|>"),
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"x\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        var assistant = convo.Messages.First(m => m.Role == "assistant");
        Assert.Null(assistant.Content);                       //content that strips to empty must persist as null.
        Assert.NotNull(assistant.ToolCalls);                  //tool calls keep the record valid even with null content.
        Assert.Equal(1, assistant.Stripped);
    }

    [Fact]
    public async Task Reasoning_channel_is_stripped_and_counted()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.ReasoningDelta("<|tool_call_begin|>thinking"),
            new StreamEvent.TextDelta("answer"),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        var last = convo.Messages[^1];
        Assert.Equal("thinking", last.ReasoningContent);
        Assert.Equal(1, last.Stripped);
    }

    [Fact]
    public async Task Truncated_stream_still_strips_before_the_marker()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("<|tool_call_begin|>partial"),
            new StreamEvent.Truncated());

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Equal("partial [truncated]", convo.Messages[^1].Content);
        Assert.Equal(1, convo.Messages[^1].Stripped);
    }

    [Fact]
    public async Task Tool_results_and_user_text_pass_through_verbatim()
    {
        //a tool result holding ChatML tokens must reach the record untouched (the shape read_file gives for a template)
        var (loop, client, _, convo, obs) = Setup(new TemplateEchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "template_echo", "{}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "read the template <|tool_call_begin|> please", obs, default);

        Assert.Equal("read the template <|tool_call_begin|> please",
            convo.Messages.First(m => m.Role == "user").Content);           //user text must pass through the loop verbatim.
        Assert.Equal("<|im_start|>user<|im_end|>",
            convo.Messages.First(m => m.Role == "tool").Content);           //tool text must pass through the loop verbatim.
    }

    //the think tag goes and the words around it stay as the model said them, the repeated sentence included
    [Fact]
    public async Task A_think_tag_in_the_answer_is_stripped_and_counted()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("Wrote it.\n</think>\n\nWrote it."),
            new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        var last = convo.Messages[^1];
        Assert.Equal("Wrote it.\n\n\nWrote it.", last.Content);
        Assert.Equal(1, last.Stripped);
    }

    //the strip runs before the empty-turn check, so an answer that was only think tags is an empty turn
    [Fact]
    public async Task An_answer_of_think_tags_alone_is_an_empty_turn()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("<think></think>"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.DoesNotContain(convo.Messages, m => m.Role == "assistant");
        Assert.Contains(obs.Warnings, w => w.Contains("empty turn"));
    }

    //a tool call's arguments are the write channel and a tool result is no model output, so the tags pass both untouched
    [Fact]
    public async Task Think_tags_in_a_tool_call_argument_and_its_result_pass_through()
    {
        var (loop, client, _, convo, obs) = Setup(new EchoTool());
        client.EnqueueTurn(
            new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"<think>x</think>\"}")),
            new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));

        await loop.RunTurnAsync(convo, "hi", obs, default);

        var call = convo.Messages.First(m => m.Role == "assistant").ToolCalls!.Single();
        Assert.Equal("{\"msg\":\"<think>x</think>\"}", call.ArgumentsJson);
        Assert.Equal("echo: <think>x</think>", convo.Messages.First(m => m.Role == "tool").Content);
    }

    [Fact]
    public async Task Strip_warning_fires_once_per_session_but_counts_stamp_every_record()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("<|tool_call_begin|>a"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "one", obs, default);
        client.EnqueueTurn(new StreamEvent.TextDelta("<|tool_call_end|>b"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "two", obs, default);

        Assert.Single(obs.Warnings, w => w.Contains("removed a stray"));
        Assert.Equal(1, convo.Messages[^1].Stripped);         //the second record must still hold its strip count.
    }

    [Fact]
    public async Task ResetStripWarning_re_arms_the_notice_for_a_new_session()
    {
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("<|tool_call_begin|>a"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(convo, "one", obs, default);

        loop.ResetStripWarning();                             //the /new handlers call this method

        var freshConvo = new Conversation(null);
        client.EnqueueTurn(new StreamEvent.TextDelta("<|tool_call_end|>b"), new StreamEvent.Finished("stop", null));
        await loop.RunTurnAsync(freshConvo, "two", obs, default);

        Assert.Equal(2, obs.Warnings.Count(w => w.Contains("removed a stray")));
    }

    [Fact]
    public async Task Strip_notice_does_not_clobber_the_turn_error()
    {
        //a turn truncated by the token limit keeps that diagnostic in LastError, the strip notice goes to the observer only
        var (loop, client, _, convo, obs) = Setup();
        client.EnqueueTurn(
            new StreamEvent.TextDelta("<|tool_call_begin|>partial"),
            new StreamEvent.Finished("length", null));

        var result = await loop.RunTurnAsync(convo, "hi", obs, default);

        Assert.Contains("finish_reason=length", result.LastError);
        Assert.Contains(obs.Warnings, w => w.Contains("removed a stray"));
    }

    //a tool that answers as run_agent does, flagged or not, with a text a budget case can size, and one that cancels the turn while it runs
    private sealed class PromptingTool(string name, bool prompted = true, string text = "done", CancellationTokenSource? cancels = null) : ITool
    {
        public string Name => name;
        public string Description => "prompts the server";
        public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
        {
            if (cancels is not null)
            {
                cancels.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new ToolResult(text) { Prompted = prompted });
        }
    }

    private const string RereadRow = "re-read 22,051 tokens after run_agent";

    private static string CachedTimings(int cached) => $$"""{"cache_n":{{cached}},"prompt_n":100,"prompt_ms":1000}""";

    private static int _rowCallId;

    //one round: the calls named, or a short reply when none, then the finish with the usage and timings the server sent
    private static StreamEvent[] RowRound(Usage? usage, string? timings, params string[] calls) =>
        calls.Length == 0
            ? [new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", usage, timings)]
            : [.. calls.Select(c => (StreamEvent)new StreamEvent.ToolCallReady(new ToolCall("r" + Interlocked.Increment(ref _rowCallId), c, "{}"))),
                new StreamEvent.Finished("tool_calls", usage, timings)];

    private static List<string> RereadRows(RecordingObserver obs) => [.. obs.Warnings.Where(w => w.StartsWith("re-read", StringComparison.Ordinal))];

    private static (AgentLoop Loop, FakeChatClient Client, HookBus Hooks, RecordingObserver Obs) RowLoop(ITool[] tools,
        int? budgetTokens = null, ICompactionHandler? compaction = null, double? autoCompactAt = null, ContextUsageState? usageState = null)
    {
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        foreach (var t in tools) reg.Register(t);
        var hooks = new HookBus();
        var loop = new AgentLoop(client, reg, hooks, new TestToolContext(Path.GetTempPath()), "m",
            budgetTokens: budgetTokens, compaction: compaction, usageState: usageState, autoCompactAt: autoCompactAt);
        return (loop, client, hooks, new RecordingObserver());
    }

    private static ITool[] AgentAndPlain(bool prompted = true) => [new PromptingTool("run_agent", prompted), new PromptingTool("plain", prompted: false)];

    //the previous prompt less what the slot held, on the request after the call. round 2 reports 22,166 of its own, and a silent round 2 still spends the mark so round 3 writes nothing
    [Theory]
    [InlineData(0, 1990, RereadRow)]
    [InlineData(1512, 1990, "re-read 20,539 tokens after run_agent")]
    [InlineData(22050, 1990, null)]
    [InlineData(22050, 22051, "re-read 1 token after run_agent")]
    [InlineData(22051, 22051, null)]
    [InlineData(22143, 1990, null)]
    public async Task THE_REQUEST_AFTER_A_PROMPTING_CALL_STATES_THE_TOKENS_IT_READ_AGAIN(int cached, int heldBefore, string? row)
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(heldBefore), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10), CachedTimings(cached), "plain"));
        client.EnqueueTurn(RowRound(new Usage(22200, 10), CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(3, client.Requests.Count);
        string[] expected = row is null ? [] : [row];
        Assert.Equal(expected, RereadRows(obs));
        Assert.DoesNotContain(client.Requests.SelectMany(r => r.Messages), m => m.Content?.Contains("re-read", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task AN_UNFLAGGED_TOOL_OF_THE_SAME_NAME_WRITES_NO_ROW()
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain(prompted: false));
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10), CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //the finishing request's own timings decide, an earlier request's timings or a provider's cached count never stand in
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_REQUEST_THAT_SENT_NO_TIMINGS_WRITES_NO_ROW(bool providerCount)
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10, providerCount ? 0 : null), null));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //a cut between the flagged round's request and the next explains a loss of its own, so no row. the same five rounds uncut write it
    [Theory]
    [InlineData(1_700, false)]
    [InlineData(100_000, true)]
    public async Task A_MOVED_FRONTIER_WRITES_NO_ROW(int budget, bool written)
    {
        var usage = new ContextUsageState();
        var big = new string('b', 5000);
        var (loop, client, _, obs) = RowLoop([new PromptingTool("run_agent", text: new string('a', 2000)),
            new PromptingTool("big", prompted: false, text: big), new PromptingTool("plain", prompted: false)], budgetTokens: budget, usageState: usage);
        client.EnqueueTurn(RowRound(null, null, "big"));
        client.EnqueueTurn(RowRound(null, null, "plain"));
        client.EnqueueTurn(RowRound(null, null, "plain"));
        client.EnqueueTurn(RowRound(new Usage(1100, 10), CachedTimings(900), "run_agent"));   //below the 1329 estimated, so the ratio stays 1.0, and with the 500 the next round adds the count of 1600 crosses the 1530 line of the small window
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(5, client.Requests.Count);
        Assert.Equal(1.0, usage.Ratio);
        Assert.Contains(client.Requests[3].Messages, m => m.Role == "tool" && m.Content == big);
        Assert.Equal(written, client.Requests[4].Messages.Any(m => m.Role == "tool" && m.Content == big));
        string[] expected = written ? ["re-read 1,100 tokens after run_agent"] : [];
        Assert.Equal(expected, RereadRows(obs));
    }

    //a proactive compaction that returns nothing clears the mark, and the same two rounds with no compaction armed write the row
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_FAILED_PROACTIVE_COMPACTION_CLEARS_THE_MARK(bool armed)
    {
        var usage = new ContextUsageState();
        var handler = armed ? new FakeCompactionHandler(null) : null;
        var (loop, client, _, obs) = RowLoop(AgentAndPlain(), budgetTokens: 2000, compaction: handler, autoCompactAt: armed ? 0.5 : null, usageState: usage);
        client.EnqueueTurn(RowRound(new Usage(1000, 10), CachedTimings(900), "run_agent"));   //the estimate of a 4,000-char message, so the ratio stays 1.0
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), new string('x', 4000), obs, default);

        Assert.Equal(1.0, usage.Ratio);
        Assert.Equal(armed ? 1 : 0, handler?.Calls ?? 0);
        Assert.Equal(armed, obs.Warnings.Any(w => w.StartsWith("auto-compact failed", StringComparison.Ordinal)));
        string[] expected = armed ? [] : ["re-read 1,000 tokens after run_agent"];
        Assert.Equal(expected, RereadRows(obs));
    }

    //an adopted compaction is silent through the usage state's clear and not the mark's, so this case guards nothing of the mark
    [Fact]
    public async Task AN_ADOPTED_PROACTIVE_COMPACTION_WRITES_NO_ROW()
    {
        var handler = new FakeCompactionHandler(new CompactionResult("s", [new ChatMessage("user", "u")], null));
        var (loop, client, _, obs) = RowLoop(AgentAndPlain(), budgetTokens: 2000, compaction: handler, autoCompactAt: 0.5);
        client.EnqueueTurn(RowRound(new Usage(1000, 10), CachedTimings(900), "run_agent"));
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), new string('x', 4000), obs, default);

        Assert.Equal(1, handler.Calls);
        Assert.Empty(RereadRows(obs));
    }

    //the mark belongs to its turn, so a turn cancelled before the request after the call leaves nothing for the next one
    [Fact]
    public async Task THE_MARK_DIES_WITH_ITS_TURN()
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        using var cts = new CancellationTokenSource();
        client.OnRequest = () => { if (client.Requests.Count == 2) cts.Cancel(); };
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10), CachedTimings(0)));
        var convo = new Conversation(null);

        var first = await loop.RunTurnAsync(convo, "go", obs, cts.Token);
        client.EnqueueTurn(RowRound(new Usage(22200, 10), CachedTimings(7000), "plain"));   //the next turn's own high mark, so only a mark that outlived its turn could write
        client.EnqueueTurn(RowRound(new Usage(22300, 10), CachedTimings(0)));
        await loop.RunTurnAsync(convo, "again", obs, default);

        Assert.Equal(TurnOutcome.Cancelled, first.Outcome);
        Assert.Equal(4, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //the row names the round's first call that prompted the server, as the loop holds its name, and an unflagged call before it is passed over
    [Theory]
    [InlineData("run_agent", "other_agent")]
    [InlineData("other_agent", "run_agent")]
    public async Task THE_ROW_NAMES_THE_FIRST_PROMPTING_CALL_OF_THE_ROUND(string first, string second)
    {
        var (loop, client, _, obs) = RowLoop([new PromptingTool("plain", prompted: false), new PromptingTool("run_agent"), new PromptingTool("other_agent")]);
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "plain", first, second));
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal([$"re-read 22,051 tokens after {first}"], RereadRows(obs));
    }

    //the row reaches the screen and never the turn's error, which keeps the warning the round raised before it
    [Fact]
    public async Task THE_ROW_LEAVES_THE_TURNS_ERROR_TO_THE_WARNING_BEFORE_IT()
    {
        var usage = new ContextUsageState();
        var (loop, client, _, obs) = RowLoop(AgentAndPlain(), budgetTokens: 100, usageState: usage);
        client.EnqueueTurn(RowRound(new Usage(1000, 10), CachedTimings(900), "run_agent"));   //the estimate of a 4,000-char message, so the ratio stays 1.0
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        var result = await loop.RunTurnAsync(new Conversation(null), new string('x', 4000), obs, default);

        Assert.Equal(1.0, usage.Ratio);
        Assert.Equal(["re-read 1,000 tokens after run_agent"], RereadRows(obs));
        Assert.StartsWith("context estimate exceeds the window", result.LastError);
    }

    //a tool_result handler that replaces the text the model reads leaves the flag the tool set
    [Fact]
    public async Task A_REPLACED_RESULT_KEEPS_THE_ROW()
    {
        var (loop, client, hooks, obs) = RowLoop(AgentAndPlain());
        hooks.OnToolResult(_ => Task.FromResult<ToolResult?>(new ToolResult("replaced")));
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Contains(client.Requests[1].Messages, m => m.Role == "tool" && m.Content == "replaced");
        Assert.Equal([RereadRow], RereadRows(obs));
    }

    //a tool that throws returns nothing to carry the flag, as a child that failed does
    [Fact]
    public async Task A_THROWING_TOOL_WRITES_NO_ROW()
    {
        var (loop, client, _, obs) = RowLoop([new ThrowingTool()]);
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "bomb"));
        client.EnqueueTurn(RowRound(null, CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //a prompting call cancelled while it runs leaves no result, so the next turn reads nothing against it
    [Fact]
    public async Task A_PROMPTING_CALL_CANCELLED_WHILE_IT_RUNS_WRITES_NO_ROW()
    {
        using var cts = new CancellationTokenSource();
        var (loop, client, _, obs) = RowLoop([new PromptingTool("run_agent", cancels: cts), new PromptingTool("plain", prompted: false)]);
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        var convo = new Conversation(null);

        var first = await loop.RunTurnAsync(convo, "go", obs, cts.Token);
        client.EnqueueTurn(RowRound(new Usage(22200, 10), CachedTimings(7000), "plain"));
        client.EnqueueTurn(RowRound(new Usage(22300, 10), CachedTimings(0)));
        await loop.RunTurnAsync(convo, "again", obs, default);

        Assert.Equal(TurnOutcome.Cancelled, first.Outcome);
        Assert.Equal(3, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //two prompting rounds in a row write a row each, the mark cleared at one finish and set again by that round's call
    [Fact]
    public async Task EACH_PROMPTING_ROUND_WRITES_ITS_OWN_ROW()
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        client.EnqueueTurn(RowRound(new Usage(22051, 10), CachedTimings(1990), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10), CachedTimings(0), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22200, 10), CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal([RereadRow, "re-read 22,166 tokens after run_agent"], RereadRows(obs));
    }

    //a template that renders the previous prompt's tail anew leaves a healthy slot a few tokens short of it. the slot still holds more than it did earlier in the turn
    [Theory]
    [InlineData(7105, null)]
    [InlineData(0, "re-read 7,110 tokens after run_agent")]
    public async Task A_TAIL_THE_TEMPLATE_RENDERS_AGAIN_IS_NO_LOSS(int cached, string? row)
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        client.EnqueueTurn(RowRound(new Usage(7110, 10), CachedTimings(7058), "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(7292, 10), CachedTimings(cached)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        string[] expected = row is null ? [] : [row];
        Assert.Equal(expected, RereadRows(obs));
    }

    //with no cached count from an earlier request of the turn there is nothing for the slot to fall below
    [Fact]
    public async Task NO_CACHED_COUNT_BEFORE_THE_CALL_WRITES_NO_ROW()
    {
        var (loop, client, _, obs) = RowLoop(AgentAndPlain());
        client.EnqueueTurn(RowRound(new Usage(22051, 10), null, "run_agent"));
        client.EnqueueTurn(RowRound(new Usage(22166, 10), CachedTimings(0)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(RereadRows(obs));
    }

    //a cut rebuilds the prompt, so the turn's high mark starts again there and a later healthy slot is not read against the uncut prompt's count
    [Theory]
    [InlineData(595, null)]
    [InlineData(0, "re-read 600 tokens after run_agent")]
    public async Task A_CUT_STARTS_THE_HIGH_MARK_AGAIN(int cached, string? row)
    {
        var usage = new ContextUsageState();
        var big = new string('b', 5000);
        var (loop, client, _, obs) = RowLoop([new PromptingTool("run_agent"), new PromptingTool("big", prompted: false, text: big),
            new PromptingTool("plain", prompted: false), new PromptingTool("pad", prompted: false, text: new string('p', 2000))], budgetTokens: 1_700, usageState: usage);
        client.EnqueueTurn(RowRound(null, null, "big"));
        client.EnqueueTurn(RowRound(null, null, "plain"));
        client.EnqueueTurn(RowRound(null, null, "plain"));
        client.EnqueueTurn(RowRound(new Usage(1250, 10), CachedTimings(1200), "pad"));   //the uncut prompt's high mark
        client.EnqueueTurn(RowRound(new Usage(600, 10), CachedTimings(300), "run_agent"));   //the first cut request, under its own estimate
        client.EnqueueTurn(RowRound(null, CachedTimings(cached)));

        await loop.RunTurnAsync(new Conversation(null), "go", obs, default);

        Assert.Equal(6, client.Requests.Count);
        Assert.Equal(1.0, usage.Ratio);
        Assert.Contains(client.Requests[3].Messages, m => m.Role == "tool" && m.Content == big);
        Assert.DoesNotContain(client.Requests[4].Messages, m => m.Role == "tool" && m.Content == big);
        string[] expected = row is null ? [] : [row];
        Assert.Equal(expected, RereadRows(obs));
    }

    //an adopted compaction rebuilds the prompt, before a round or in the rescue of an overflow, and the high mark starts again with it
    [Theory]
    [InlineData(false, 45, null)]
    [InlineData(false, 0, "re-read 50 tokens after run_agent")]
    [InlineData(true, 45, null)]
    [InlineData(true, 0, "re-read 50 tokens after run_agent")]
    public async Task AN_ADOPTED_COMPACTION_STARTS_THE_HIGH_MARK_AGAIN(bool rescue, int cached, string? row)
    {
        var handler = new FakeCompactionHandler(new CompactionResult("s", [new ChatMessage("user", "u")], null));
        var (loop, client, _, obs) = rescue
            ? RowLoop(AgentAndPlain(), compaction: handler)
            : RowLoop(AgentAndPlain(), budgetTokens: 2000, compaction: handler, autoCompactAt: 0.5);
        client.EnqueueTurn(RowRound(new Usage(1000, 10), CachedTimings(900), "plain"));   //the uncompacted prompt's high mark
        if (rescue) client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        client.EnqueueTurn(RowRound(new Usage(50, 10), CachedTimings(10), "run_agent"));
        client.EnqueueTurn(RowRound(null, CachedTimings(cached)));

        await loop.RunTurnAsync(new Conversation(null), new string('x', 4000), obs, default);

        Assert.Equal(1, handler.Calls);
        string[] expected = row is null ? [] : [row];
        Assert.Equal(expected, RereadRows(obs));
    }
}
