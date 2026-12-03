using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//a reply the server cut part way: a written answer is kept and continued, anything less is dropped and asked for again
public class ResendLoopTests
{
    private sealed class Observer : ITurnObserver
    {
        public readonly List<string> Lines = new();
        public readonly List<string> Asides = new();
        public readonly List<(int Tried, int Of, TimeSpan Wait, string Said)> Waits = new();
        public Action? OnWait;
        public Action<string>? OnLine;
        public void OnTextDelta(string t) { }
        public void OnReasoningDelta(string t) { }
        public void OnToolCallStart(ToolCall c) { }
        public void OnToolResult(ToolCall c, ToolResult r) { }
        public void OnWarning(string m)
        {
            Lines.Add(m);
            OnLine?.Invoke(m);
        }
        public void OnAside(string m)
        {
            Asides.Add(m);
            OnWarning(m);
        }
        public void OnUsage(Usage u) { }
        public void OnResendWait(int tried, int of, TimeSpan wait, string said)
        {
            Waits.Add((tried, of, wait, said));
            OnWait?.Invoke();
        }
    }

    private static (AgentLoop Loop, FakeChatClient Client, Conversation Convo, Observer Obs) Setup(int? maxRounds = null)
    {
        var client = new FakeChatClient();
        var registry = new ToolRegistry();
        registry.Register(new EchoTool());
        var convo = new Conversation("sys");
        return (new AgentLoop(client, registry, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", maxRounds: maxRounds), client, convo, new Observer());
    }

    private static StreamEvent.Truncated Cut(int tried = 0, int of = 10, TimeSpan? wait = null) =>
        new("endpoint x: busy") { Again = tried < of ? new Resend(wait ?? TimeSpan.Zero, of) : null, Tried = tried };

    private static readonly StreamEvent Stop = new StreamEvent.Finished("stop", null);

    [Fact]
    public async Task A_written_answer_is_kept_and_continued()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("first half"), Cut());
        client.EnqueueTurn(new StreamEvent.TextDelta("second half"), Stop);

        var result = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(["system", "user", "assistant", "user", "assistant"], convo.Messages.Select(m => m.Role));
        Assert.Equal("first half [truncated]", convo.Messages[2].Content);
        Assert.Equal(ContinueRecord.Text, convo.Messages[3].Content);
        Assert.Equal(ContinueRecord.By, convo.Messages[3].By);
        Assert.Equal("second half", convo.Messages[4].Content);
        Assert.Equal((1, 10, TimeSpan.Zero, "endpoint x: busy"), obs.Waits.Single());
        Assert.Equal(1, client.Requests[1].Tried);
        Assert.Contains("reply cut off by the server, asked to continue", obs.Asides);
    }

    [Fact]
    public async Task Thinking_alone_is_dropped_and_the_same_request_goes_again()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.ReasoningDelta("hm"), Cut());
        client.EnqueueTurn(new StreamEvent.TextDelta("answer"), Stop);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(["system", "user", "assistant"], convo.Messages.Select(m => m.Role));
        Assert.Equal("answer", convo.Messages[2].Content);
        Assert.Equal(client.Requests[0].Messages, client.Requests[1].Messages);
        Assert.Contains("server hiccup, replied on retry 1/10", obs.Asides);
    }

    //the line is saved where it is raised, so it follows the answer when the session is opened again
    [Fact]
    public async Task The_answered_line_comes_after_the_answer_is_recorded()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.ReasoningDelta("hm"), Cut());
        client.EnqueueTurn(new StreamEvent.TextDelta("answer"), Stop);
        string? last = null;
        obs.OnLine = m => { if (m == "server hiccup, replied on retry 1/10") last = convo.Messages[^1].Content; };

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal("answer", last);
    }

    [Fact]
    public async Task An_unfinished_tool_call_is_dropped_and_never_run()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.ToolCallDelta("echo", "{\"ms", 0), Cut());
        client.EnqueueTurn(new StreamEvent.TextDelta("answer"), Stop);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.DoesNotContain(convo.Messages, m => m.Role == "tool" || m.ToolCalls is not null);
        Assert.Contains("reply cut off · 1 tool call discarded, not run", obs.Asides);
    }

    [Fact]
    public async Task The_count_starts_again_once_a_round_answers()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.ReasoningDelta("hm"), Cut(tried: 3));
        client.EnqueueTurn(new StreamEvent.ToolCallReady(new ToolCall("c1", "echo", "{\"msg\":\"a\"}")), new StreamEvent.Finished("tool_calls", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), Stop);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal([0, 4, 0], client.Requests.Select(r => r.Tried));
    }

    [Fact]
    public async Task A_cut_with_no_tries_left_ends_the_turn_as_it_did()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.TextDelta("half"), Cut(tried: 10));

        var result = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal(TurnOutcome.Truncated, result.Outcome);
        Assert.Equal("endpoint x: busy", result.LastError);
        Assert.Equal("half [truncated]", convo.Messages[^1].Content);
        Assert.Empty(obs.Waits);
    }

    [Fact]
    public async Task A_cancel_during_the_wait_leaves_no_continue_message()
    {
        using var cts = new CancellationTokenSource();
        var (loop, client, convo, obs) = Setup();
        obs.OnWait = cts.Cancel;
        client.EnqueueTurn(new StreamEvent.TextDelta("half"), Cut(wait: TimeSpan.FromMinutes(5)));

        var result = await loop.RunTurnAsync(convo, "go", obs, cts.Token);

        Assert.Equal(TurnOutcome.Cancelled, result.Outcome);
        Assert.Equal("half [truncated]", convo.Messages[^1].Content);
        Assert.Single(client.Requests);
        Assert.Contains("turn cancelled", obs.Lines);
    }

    [Fact]
    public async Task A_resent_round_does_not_spend_a_childs_round_limit()
    {
        var (loop, client, convo, obs) = Setup(maxRounds: 1);
        client.EnqueueTurn(new StreamEvent.ReasoningDelta("hm"), Cut());
        client.EnqueueTurn(new StreamEvent.TextDelta("answer"), Stop);

        var result = await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal((TurnOutcome.Completed, 1), (result.Outcome, result.Rounds));
    }

    [Fact]
    public async Task A_wait_before_output_is_told_and_its_answer_counted()
    {
        var (loop, client, convo, obs) = Setup();
        client.EnqueueTurn(new StreamEvent.Waiting(1, 10, TimeSpan.Zero, "endpoint x: busy"),
            new StreamEvent.Waiting(2, 10, TimeSpan.Zero, "endpoint x: busy"), new StreamEvent.TextDelta("ok"), Stop);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Equal([1, 2], obs.Waits.Select(w => w.Tried));
        Assert.Single(obs.Asides, "server hiccup, replied on retry 2/10");
    }
}

public class ResendRowTests
{
    [Fact]
    public void A_restored_continue_message_is_a_notice_and_never_the_users_words()
    {
        var convo = new Conversation("sys");
        convo.AddAssistant("half" + TurnLines.TruncatedMark);
        convo.Append(ContinueRecord.Build(convo));
        var obs = new RecordingObserver();
        var typed = new List<string>();
        var pictures = new List<ChatMessage>();

        Gatto.Repl.Repl.ReplayTranscript(convo.Messages, obs, typed.Add, _ => { }, echoImages: pictures.Add);

        Assert.Empty(typed);
        Assert.Empty(pictures);
        Assert.Contains(ContinueRecord.Notice, obs.Warnings);
    }

    [Fact]
    public void The_row_counts_down_and_names_the_key()
    {
        Assert.Equal("x server failed, retry 2 of 10 in 18s · Ctrl+C to stop",
            Gatto.Repl.Render.Chrome.ChromeTicker.ResendRow("x", 2, 10, 17_400, Gatto.Terminal.GlyphSet.Unicode));
    }
}
