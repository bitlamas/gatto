using System.Linq;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Memory;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

public class CompactorTests
{
    //an sse chunk in the exact shape that llama.cpp emits.
    private static string Chunk(string deltaJson, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private const string Summary = "Task / goal: go.\n\nImmediate next step: go on.";
    private const string TextCall = "The file was truncated. Let me get the rest before writing the summary.\n\n<tool_call>\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>";

    private static Conversation SmallConvo()
    {
        var c = new Conversation("sys");
        c.AddUser("hello");
        c.AddAssistant("hi there");
        return c;
    }

    [Fact]
    public async Task SummarizeAsync_StripsTools_AndReturnsScriptedSummary()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"content\":\"Immediate next step: SUMMARY TEXT\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var compactor = new Compactor(client, "m");

        var summary = await compactor.SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        Assert.Equal("Immediate next step: SUMMARY TEXT", summary);
        //the request must hold no tools key, a summarizer never calls tools
        Assert.False(server.LastRequestBody!.Value.TryGetProperty("tools", out _));
        //the request ends with the fixed template prompt as the final user message.
        var messages = server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("user", messages[^1].GetProperty("role").GetString());
    }

    //the summary request starts as the loop's last request did, the same tools, overrides and shaped messages, so the server reuses its cache and reads only the new tail
    [Fact]
    public async Task The_summary_request_starts_with_the_loops_request_and_forbids_tool_calls()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"hi there\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"Immediate next step: SUMMARY\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var tools = new ToolRegistry();
        tools.Register(new ReadFileTool());
        var body = JsonDocument.Parse("""{"chat_template_kwargs":{"enable_thinking":true}}""").RootElement.Clone();
        var loop = new AgentLoop(client, tools, new HookBus(), new TestToolContext(Path.GetTempPath()), "m",
            bodyOverrides: body, reasoningHistory: ReasoningHistory.None);
        var convo = new Conversation("sys");
        await loop.RunTurnAsync(convo, "hello", new RecordingObserver(), default);

        var summary = await new Compactor(client, "m", loop.RequestShape).SummarizeAsync(convo, new RecordingObserver(), default);

        Assert.Equal("Immediate next step: SUMMARY", summary);
        var turn = server.RequestBodies[0];
        var summarize = server.RequestBodies[1];
        Assert.Equal(turn.GetProperty("tools").GetRawText(), summarize.GetProperty("tools").GetRawText());
        Assert.Equal("none", summarize.GetProperty("tool_choice").GetString());
        Assert.Equal(turn.GetProperty("chat_template_kwargs").GetRawText(), summarize.GetProperty("chat_template_kwargs").GetRawText());
        var turnMessages = turn.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
        var summaryMessages = summarize.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
        Assert.Equal(turnMessages, summaryMessages.Take(turnMessages.Count));
    }

    //the loop's request as sent carries the role's thinking suffix on the turn's user message, so the summary request does too, or it diverges there
    [Fact]
    public async Task The_summary_request_keeps_the_thinking_suffix_the_loop_sent()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"hi there\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"Immediate next step: SUMMARY\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(Path.GetTempPath()), "m",
            promptSuffix: "/think");
        var convo = new Conversation("sys");
        await loop.RunTurnAsync(convo, "hello", new RecordingObserver(), default);

        var summary = await new Compactor(client, "m", loop.RequestShape).SummarizeAsync(
            convo, new RecordingObserver(), default, windowTokens: 65_536);

        Assert.Equal("Immediate next step: SUMMARY", summary);
        var turnMessages = server.RequestBodies[0].GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
        var summaryMessages = server.RequestBodies[1].GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToList();
        Assert.Contains("/think", turnMessages[^1]);
        Assert.Equal(turnMessages, summaryMessages.Take(turnMessages.Count));
        Assert.Contains("hi there", summaryMessages[turnMessages.Count]);
    }

    //an override that limits output would cut the summary, and it never touches the prompt, so the summary request drops it and keeps the rest
    [Fact]
    public async Task The_summary_request_drops_overrides_that_limit_output()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"Immediate next step: SUMMARY\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var body = JsonDocument.Parse("""
            {"max_tokens":50,"max_completion_tokens":50,"n_predict":50,"grammar":"root ::= \"x\"","json_schema":{},"response_format":{"type":"json_object"},"chat_template_kwargs":{"enable_thinking":true}}
            """).RootElement.Clone();
        var shape = new RequestShape(Array.Empty<ToolSpec>(), null, body, ReasoningHistory.All);

        await new Compactor(client, "m", shape).SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        var sent = server.RequestBodies[0];
        foreach (var key in new[] { "max_tokens", "max_completion_tokens", "n_predict", "grammar", "json_schema", "response_format" })
            Assert.False(sent.TryGetProperty(key, out _), key);
        Assert.True(sent.TryGetProperty("chat_template_kwargs", out _));
    }

    //a summary cut at the output limit beside the whole conversation is asked again from the shortened copy
    [Fact]
    public async Task A_summary_cut_beside_the_whole_conversation_falls_back_to_the_shortened_copy()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var sent = convo.Messages.ToArray();
        var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, n) => n == 1
            ? new StreamEvent[] { new StreamEvent.TextDelta("half"), new StreamEvent.Finished("length", null) }
            : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var observer = new RecordingObserver();

        var summary = await new Compactor(client, "m", shape).SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536);

        Assert.Equal(Summary, summary);
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains(observer.Warnings, w => w.Contains("shortened copy"));
    }

    //a reply with none of the headings is not a summary, so the shortened copy is asked again with no tools listed
    [Fact]
    public async Task A_reply_that_is_no_summary_beside_the_whole_conversation_is_asked_again_from_a_tool_free_shortened_copy()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var sent = convo.Messages.ToArray();
        var tools = new[] { new ToolSpec("read_file", "reads", JsonDocument.Parse("{\"type\":\"object\"}").RootElement) };
        var shape = new RequestShape(tools, null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, n) => n == 1
            ? new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) }
            : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var observer = new RecordingObserver();

        var summary = await new Compactor(client, "m", shape).SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536);

        Assert.Equal(Summary, summary);
        Assert.Equal(2, client.Requests.Count);
        Assert.Same(tools, client.Requests[0].Tools);
        Assert.Equal("none", client.Requests[0].ToolChoice);
        Assert.Null(client.Requests[1].Tools);
        Assert.Null(client.Requests[1].ToolChoice);
        Assert.Contains(observer.Warnings, w => w.Contains("shortened copy"));
    }

    //a call written as text on the shortened copy earns one second attempt, and a second rejection fails with its reason, which turns auto-compaction off for the session
    [Fact]
    public async Task A_reply_that_is_no_summary_on_the_shortened_copy_is_asked_once_more_and_the_second_rejection_names_why()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) });
        var compactor = new Compactor(client, "m");
        var observer = new RecordingObserver();

        Assert.Null(await compactor.SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536));
        Assert.Equal(2, client.Requests.Count);   //the shortened copy asked twice, no third
        Assert.Equal("the reply holds none of the summary's headings, so it is not a summary", compactor.LastFailure);   //no store, so the verdict comes alone
        Assert.Contains(observer.Warnings, w => w.Contains("asking it once more"));
    }

    //the second attempt is only for a rejection, a shortened copy that answers with a summary is not asked again
    [Fact]
    public async Task A_rejection_then_a_summary_on_the_shortened_copy_returns_the_summary_after_two_requests()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, n) => n == 1
            ? new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) }
            : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var compactor = new Compactor(client, "m");

        Assert.Equal(Summary, await compactor.SummarizeAsync(convo, new RecordingObserver(), CancellationToken.None, windowTokens: 65_536));
        Assert.Equal(2, client.Requests.Count);
    }

    //both rejections of one compaction go to the file beside the session, each under a line naming its attempt, and only the retry warning names that file
    [Fact]
    public async Task Both_rejections_are_kept_beside_the_session_and_only_the_retry_warning_names_the_file()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("sys");
            convo.AddUser("go");
            sessions.Save(convo);

            var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) });
            var compactor = new Compactor(client, "m", keepRejectedIn: sessions);
            var observer = new RecordingObserver();
            Assert.Null(await compactor.SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536));

            var kept = SessionFiles.RejectedText(sessions.CurrentPath!);
            Assert.StartsWith("the reply holds none of the summary's headings", compactor.LastFailure);
            Assert.DoesNotContain("rejected replies kept at", compactor.LastFailure);   //a line before it already named the file
            var naming = Assert.Single(observer.Warnings, w => w.Contains("rejected replies kept at"));
            Assert.Contains("asking it once more", naming);
            var text = File.ReadAllText(kept);
            Assert.Contains("=== rejected reply from the shortened copy ===", text);
            Assert.Contains("=== rejected reply from the shortened copy again ===", text);
            Assert.Equal(2, text.Split(TextCall).Length - 1);   //both replies whole
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //the recovered case: the rejection beside the whole conversation is kept even when the shortened copy is accepted, and its warning names the file
    [Fact]
    public async Task A_rejection_beside_the_whole_conversation_is_kept_even_when_the_shortened_copy_is_accepted()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("s");
            convo.AddUser("go");
            sessions.Save(convo);
            var sent = convo.Messages.ToArray();
            var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
            var client = new ScriptedClient((_, n) => n == 1
                ? new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) }
                : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
            var observer = new RecordingObserver();

            var summary = await new Compactor(client, "m", shape, keepRejectedIn: sessions).SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536);

            Assert.Equal(Summary, summary);
            var text = File.ReadAllText(SessionFiles.RejectedText(sessions.CurrentPath!));
            Assert.Contains("=== rejected reply beside the whole conversation ===", text);
            Assert.Contains(TextCall, text);
            //the move to the shortened copy is the only line this compaction shows, and it carries the clause once
            var naming = Assert.Single(observer.Warnings, w => w.Contains("rejected replies kept at"));
            Assert.Contains("summarizing a shortened copy", naming);
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //a whole rejection then two shortened rejections: the first line shown, the move to the shortened copy, is the one line naming the kept file
    [Fact]
    public async Task Rejections_after_a_whole_conversation_rejection_name_the_kept_file_once()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("s");
            convo.AddUser("go");
            sessions.Save(convo);
            var sent = convo.Messages.ToArray();
            var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
            var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) });
            var compactor = new Compactor(client, "m", shape, keepRejectedIn: sessions);
            var observer = new RecordingObserver();

            Assert.Null(await compactor.SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536));

            Assert.Equal(3, client.Requests.Count);   //whole, shortened, once more
            var text = File.ReadAllText(SessionFiles.RejectedText(sessions.CurrentPath!));
            Assert.Contains("=== rejected reply beside the whole conversation ===", text);
            Assert.Contains("=== rejected reply from the shortened copy ===", text);
            Assert.Contains("=== rejected reply from the shortened copy again ===", text);
            var naming = Assert.Single(observer.Warnings, w => w.Contains("rejected replies kept at"));
            Assert.Contains("summarizing a shortened copy", naming);
            Assert.DoesNotContain("rejected replies kept at",
                Assert.Single(observer.Warnings, w => w.Contains("asking it once more")));
            Assert.DoesNotContain("rejected replies kept at", compactor.LastFailure);
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //a rejection whose only line is the failure: the harsh copy keeps its reply and the verdict carries the location, no warning ran before it
    [Fact]
    public async Task A_rejection_whose_only_line_is_the_failure_names_the_kept_file()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("s");
            convo.AddUser("go");
            sessions.Save(convo);
            //no shape, so no whole attempt, the shortened request overflows without a rejection and only the harsh request is rejected
            var client = new ScriptedClient((_, n) => n == 1
                ? throw new GattoContextOverflowException("over", 70_000, 65_536)
                : new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) });
            var compactor = new Compactor(client, "m", keepRejectedIn: sessions);
            var observer = new RecordingObserver();

            Assert.Null(await compactor.SummarizeAsync(convo, observer, CancellationToken.None, windowTokens: 65_536));

            Assert.DoesNotContain(observer.Warnings, w => w.Contains("rejected replies kept at"));
            var kept = SessionFiles.RejectedText(sessions.CurrentPath!);
            Assert.StartsWith("the reply holds none of the summary's headings", compactor.LastFailure);
            Assert.EndsWith(kept, compactor.LastFailure);
            Assert.Contains("=== rejected reply from the harsh copy ===", File.ReadAllText(kept));
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //each compaction claims the clause for its own first line, so a second compaction of the same session names the kept file again
    [Fact]
    public async Task A_second_compaction_names_the_kept_file_on_its_own_first_line()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("s");
            convo.AddUser("go");
            sessions.Save(convo);
            var sent = convo.Messages.ToArray();
            var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
            var client = new ScriptedClient((_, n) => n is 1 or 3
                ? new StreamEvent[] { new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null) }
                : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
            var compactor = new Compactor(client, "m", shape, keepRejectedIn: sessions);
            var first = new RecordingObserver();
            var second = new RecordingObserver();

            Assert.Equal(Summary, await compactor.SummarizeAsync(convo, first, CancellationToken.None, windowTokens: 65_536));
            Assert.Equal(Summary, await compactor.SummarizeAsync(convo, second, CancellationToken.None, windowTokens: 65_536));

            var a = Assert.Single(first.Warnings, w => w.Contains("rejected replies kept at"));
            var b = Assert.Single(second.Warnings, w => w.Contains("rejected replies kept at"));
            Assert.Contains("summarizing a shortened copy", a);
            Assert.Contains("summarizing a shortened copy", b);
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //a heading is matched in any case and inside markdown, and the template lets a summary skip any heading, the next step included
    [Fact]
    public async Task A_summary_with_any_of_its_headings_in_another_case_or_in_bold_is_kept()
    {
        var noNextStep = "**Task / goal:** read the sessions.\n\n**Current state:** 7 read.\n\n**Memory candidates:**\n- none";
        foreach (var text in new[] { "Task: x.\n\n**Immediate Next Step:** y.", "## immediate next step\ny.", noNextStep, "## CURRENT STATE\nidle." })
        {
            var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(text), new StreamEvent.Finished("stop", null) });
            Assert.Equal(text, await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new NullObserver(), CancellationToken.None));
        }
    }

    //the headings the check looks for are the template's own, so a reworded template cannot leave the check behind
    [Fact]
    public void Every_heading_the_check_looks_for_is_in_the_template()
    {
        foreach (var heading in Compactor.Headings)
            Assert.Contains(heading + ":", Compactor.TemplatePromptForTests, StringComparison.Ordinal);
    }

    //with too little room for the summary beside the conversation it goes to the shortened copy at once
    [Fact]
    public async Task Too_little_room_for_the_summary_goes_to_the_shortened_copy_at_once()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        for (var i = 0; i < 10; i++) { convo.AddAssistant("", new[] { Call($"c{i}") }); convo.AddToolResult($"c{i}", new Gatto.Core.Tools.ToolResult(new string('x', 25_800))); }
        var sent = convo.Messages.ToArray();
        var tools = new[] { new ToolSpec("read_file", "reads", JsonDocument.Parse("{\"type\":\"object\"}").RootElement) };
        var shape = new RequestShape(tools, null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });

        var summary = await new Compactor(client, "m", shape).SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536);

        var used = ContextBudget.Estimate(convo.Messages);
        Assert.True(used + Compactor.SummaryRoomTokens > 65_536, $"fixture at {used} tokens");
        Assert.Equal(Summary, summary);
        Assert.Single(client.Requests);
        Assert.Null(client.Requests[0].Tools);
        Assert.True(ContextBudget.Estimate(client.Requests[0].Messages) <= 65_536 * Compactor.TargetFraction
            + Compactor.TemplatePromptLengthForTests / 4);
    }

    //the server's count of the head plus the estimate since decides the fit, so a conversation the head's ratio judged too big goes whole
    [Fact]
    public async Task The_fit_reads_the_servers_count_and_sends_the_whole_conversation()
    {
        var convo = new Conversation(new string('s', 8_000));
        var usage = new ContextUsageState();
        usage.Record(promptTokens: 2_800, estimateAtRequest: 2_000, messageCount: 1);
        var sent = convo.Messages.ToArray();
        convo.AddUser("read them");
        for (var i = 0; i < 5; i++) { convo.AddAssistant("", new[] { Call($"c{i}") }); convo.AddToolResult($"c{i}", new Gatto.Core.Tools.ToolResult(new string('w', 16_000))); }
        var tools = new[] { new ToolSpec("read_file", "reads", JsonDocument.Parse("{\"type\":\"object\"}").RootElement) };
        var shape = new RequestShape(tools, null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        Assert.True((ContextBudget.Estimate(convo.Messages) + Compactor.TemplatePromptLengthForTests / 4) * usage.Ratio + Compactor.SummaryRoomTokens > 32_768, "fixture");

        await new Compactor(client, "m", shape).SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 32_768, ratio: usage.Ratio, usage: usage);

        Assert.Single(client.Requests);
        Assert.NotNull(client.Requests[0].Tools);
        Assert.Equal(convo.Messages, client.Requests[0].Messages.Take(convo.Messages.Count));
    }

    //a conversation at 91 percent with room for the summary is sent whole, no tool result stubbed
    [Fact]
    public async Task A_conversation_past_85_percent_with_room_is_sent_whole()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        for (var i = 0; i < 10; i++) { convo.AddAssistant("", new[] { Call($"c{i}") }); convo.AddToolResult($"c{i}", new Gatto.Core.Tools.ToolResult(new string('x', 23_000))); }
        var sent = convo.Messages.ToArray();
        var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });

        await new Compactor(client, "m", shape).SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536);

        var used = ContextBudget.Estimate(convo.Messages);
        Assert.True(used > 65_536 * Compactor.FitsFraction, $"fixture at {used} tokens");
        Assert.Equal(sent, client.Requests[0].Messages.Take(sent.Length));
    }

    [Fact]
    public async Task SummarizeAsync_SurfacesDeltasOnReasoningChannel()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"content\":\"Immediate next step: abc\"}"), Chunk("{\"content\":\"def\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var obs = new ReasoningRecorder();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), obs, default);

        Assert.Equal("Immediate next step: abcdef", summary);
        Assert.Equal("Immediate next step: abcdef", obs.Reasoning);   //deltas are rendered dimmed through the reasoning channel.
        Assert.Equal("", obs.Text);               //nothing reaches the plain text channel.
    }

    [Fact]
    public async Task SummarizeAsync_Truncation_ReturnsNull()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"content\":\"half\"}"), Chunk("{}", "length"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        Assert.Null(summary);
    }

    [Fact]
    public async Task SummarizeAsync_StreamDrop_ReturnsNull()
    {
        await using var server = new FakeOpenAiServer();
        //frames with no finish_reason make the client yield truncated.
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"partial\"}"), "data: [DONE]\n\n" }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        Assert.Null(summary);
    }

    [Fact]
    public async Task SummarizeAsync_Cancellation_ReturnsNull()
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("x"), new StreamEvent.Finished("stop", null));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new RecordingObserver(), cts.Token);

        Assert.Null(summary);
    }

    [Fact]
    public async Task SummarizeAsync_ConnectionFailure_ReturnsNull()
    {
        var client = new FailableChatClient();
        client.EnqueueFailure();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        Assert.Null(summary);
    }

    //a summary the server failed before its first word is asked for again, and the wait is said
    [Fact]
    public async Task SummarizeAsync_says_the_wait_and_returns_the_summary_that_follows()
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.Waiting(1, 10, TimeSpan.Zero, "endpoint x: busy"),
            new StreamEvent.TextDelta("Immediate next step: the summary"), new StreamEvent.Finished("stop", null));
        var obs = new RecordingObserver();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), obs, default);

        Assert.Equal("Immediate next step: the summary", summary);
        Assert.Contains("endpoint x: busy (retry 1 of 10)", obs.Warnings);
    }

    private sealed class ScriptedClient(Func<ChatRequest, int, IEnumerable<StreamEvent>> script) : IChatClient
    {
        public readonly List<ChatRequest> Requests = new();
        public async IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            foreach (var ev in script(request, Requests.Count)) { yield return ev; await Task.Yield(); }
        }
    }

    private sealed class NullObserver : ITurnObserver
    {
        public void OnTextDelta(string t) { }
        public void OnReasoningDelta(string t) { }
        public void OnToolCallStart(ToolCall c) { }
        public void OnToolResult(ToolCall c, Gatto.Core.Tools.ToolResult r) { }
        public void OnWarning(string m) { }
        public void OnUsage(Usage u) { }
    }

    [Fact]
    public async Task Summarize_OverLimitConversation_SendsShapedRequest()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        for (var i = 0; i < 10; i++) { convo.AddAssistant("", new[] { Call($"c{i}") }); convo.AddToolResult($"c{i}", new Gatto.Core.Tools.ToolResult(new string('x', 30_000))); }
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var summary = await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536);
        Assert.Equal(Summary, summary);
        Assert.True(ContextBudget.Estimate(client.Requests[0].Messages) <= 65_536 * Compactor.TargetFraction
            + Compactor.TemplatePromptLengthForTests / 4);
    }

    [Fact]
    public async Task Summarize_OwnOverflow_RetriesOnceHarsher_ThenSucceeds()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, n) => n == 1
            ? throw new GattoContextOverflowException("over", 70_000, 65_536)
            : new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var summary = await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536);
        Assert.Equal(Summary, summary);
        Assert.Equal(2, client.Requests.Count);
    }

    //a summary that comes back null says why, so the line that turns auto-compaction off can name the reason
    [Fact]
    public async Task A_failed_summary_names_its_reason()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        async Task<string?> ReasonFor(Func<ChatRequest, int, IEnumerable<StreamEvent>> script)
        {
            var compactor = new Compactor(new ScriptedClient(script), "m");
            Assert.Null(await compactor.SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536));
            return compactor.LastFailure;
        }

        Assert.Equal("the summary was cut at the output limit", await ReasonFor((_, _) =>
            new StreamEvent[] { new StreamEvent.TextDelta("half"), new StreamEvent.Finished("length", null) }));
        Assert.Equal("the summary came back empty", await ReasonFor((_, _) =>
            new StreamEvent[] { new StreamEvent.Finished("stop", null) }));
        Assert.Equal("the summary request did not fit the context window", await ReasonFor((_, _) =>
            throw new GattoContextOverflowException("over", null, null)));
        Assert.StartsWith("the server dropped the request: ", await ReasonFor((_, _) =>
            throw new GattoConnectionException("connection refused")));
    }

    //the provider said why the stream ended, so that is the failure and a shorter copy would meet the same answer
    [Fact]
    public async Task Truncated_said_is_the_failure_and_is_not_retried()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta("half"), new StreamEvent.Truncated("endpoint x: busy") });
        var compactor = new Compactor(client, "m");

        Assert.Null(await compactor.SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536));
        Assert.Equal("the server dropped the request: endpoint x: busy", compactor.LastFailure);
        Assert.Single(client.Requests);
    }

    //a stream that ended with no finish reason was not cut by an output limit, and a shorter copy fixes nothing
    [Fact]
    public async Task Dead_stream_is_not_called_an_output_limit()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var sent = convo.Messages.ToArray();
        var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta("half"), new StreamEvent.Truncated() });
        var compactor = new Compactor(client, "m", shape);

        Assert.Null(await compactor.SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536));
        Assert.Equal("the stream ended before the summary finished", compactor.LastFailure);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task Summarize_TwoOverflows_ReturnsNull_SessionUntouchedContract()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => throw new GattoContextOverflowException("over", null, null));
        Assert.Null(await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 65_536));
    }

    [Fact]
    public async Task Summarize_MidTurn_TemplateGainsInFlightHeading()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, midTurn: true);
        Assert.Contains("In-flight task", client.Requests[0].Messages[^1].Content);
        Assert.DoesNotContain(MemoryPiggyback.Heading, client.Requests[0].Messages[^1].Content);
        await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, midTurn: false);
        Assert.DoesNotContain("In-flight task", client.Requests[1].Messages[^1].Content);
        Assert.Contains(MemoryPiggyback.Heading, client.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task Summarize_TemplateIsFindingsAwareWithRaisedCap()
    {
        //this pins the template text only, the fake scripts the summary and a real check needs a live model
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta("x"), new StreamEvent.Finished("stop", null) });
        await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None);
        var template = client.Requests[0].Messages[^1].Content;
        Assert.Contains("Findings & facts learned", template);
        Assert.Contains("Weight the headings to the work", template);
        Assert.Contains("under 1200 words", template);
        Assert.DoesNotContain("under 600 words", template);
    }

    [Fact]
    public async Task Summarize_NeverSendsToolSpecs()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) => new StreamEvent[] { new StreamEvent.TextDelta("x"), new StreamEvent.Finished("stop", null) });
        await new Compactor(client, "m").SummarizeAsync(convo, new NullObserver(), CancellationToken.None, windowTokens: 1); //a tiny window forces the harshest shaping.
        Assert.All(client.Requests, r => Assert.Null(r.Tools));
    }

    [Fact]
    public void Continuation_keeps_the_users_words_verbatim()
    {
        //the original prompt is the only trustworthy statement of intent, so it must appear verbatim
        const string prompt = "The repo is here: C:\\x. Also please read CLAUDE.md inside that "
            + "directory, then go investigate the codebase to understand how colors work.";

        Assert.Contains(prompt, Compactor.BuildContinuationPrompt(prompt), StringComparison.Ordinal);
    }

    [Fact]
    public void Continuation_labels_before_the_prompt_and_directs_after_it()
    {
        //the neutralising label must precede the prompt and the directive must come last, or the model obeys the first imperative it sees
        var built = Compactor.BuildContinuationPrompt("go investigate the codebase");

        var label = built.IndexOf("Original request", StringComparison.Ordinal);
        var prompt = built.IndexOf("go investigate the codebase", StringComparison.Ordinal);
        var directive = built.IndexOf(Compactor.ContinuationDirective, StringComparison.Ordinal);

        Assert.InRange(label, 0, prompt);
        Assert.InRange(prompt, label, directive);
        Assert.EndsWith(Compactor.ContinuationDirective, built, StringComparison.Ordinal);
        Assert.Contains("do NOT start it over", built, StringComparison.Ordinal);
    }

    [Fact]
    public void Continuation_directive_points_at_the_heading_and_forbids_re_reading()
    {
        //the summary is the only authority, so the directive points at the heading and forbids re-reading files
        var d = Compactor.ContinuationDirective;

        Assert.Contains("Immediate next step", d, StringComparison.Ordinal);
        Assert.Contains("do not re-read files", d, StringComparison.Ordinal);
        Assert.Contains("authoritative", d, StringComparison.Ordinal);
    }

    [Fact]
    public void Template_asks_for_environment_gotchas()
    {
        //the template must ask for environment gotchas, else lessons learned mid-session die at every compaction
        Assert.Contains("Environment gotchas learned", Compactor.TemplatePromptForTests, StringComparison.Ordinal);
    }

    [Fact]
    public void TemplatePrompt_ContainsMemoryCandidatesHeading_AsLastSection()
    {
        //the memory section must come last, the extractor takes everything after the heading
        var t = Compactor.TemplatePromptForTests;

        Assert.Contains(Gatto.Core.Memory.MemoryPiggyback.Heading, t, StringComparison.Ordinal);
        Assert.True(
            t.IndexOf(Gatto.Core.Memory.MemoryPiggyback.Heading, StringComparison.Ordinal)
                > t.IndexOf("Immediate next step", StringComparison.Ordinal),
            "the Memory candidates heading must come after Immediate next step");
        Assert.Contains("This must be the last section.", t, StringComparison.Ordinal);
        //no heading may follow the memory heading, the closing paragraph is guidance
        Assert.DoesNotContain("Current state:", t[t.IndexOf(Gatto.Core.Memory.MemoryPiggyback.Heading, StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public void BuildContext_WithoutLastExchange_ExactShape()
    {
        var block = Compactor.BuildContext("the summary", "sess-abc.jsonl", null);
        Assert.Equal(
            "## Previous session summary (compacted from sess-abc.jsonl)\n\nthe summary",
            block);
    }

    [Fact]
    public void BuildContext_WithLastExchange_ExactShape()
    {
        var block = Compactor.BuildContext("the summary", "sess-abc.jsonl", ("what is 2+2?", "4"));
        Assert.Equal(
            "## Previous session summary (compacted from sess-abc.jsonl)\n\nthe summary\n\n" +
            "## Last exchange (verbatim)\n\nUser: what is 2+2?\n\nAssistant: 4",
            block);
    }

    [Fact]
    public void LastTextExchange_SkipsTrailingToolCall()
    {
        var c = new Conversation("sys");
        c.AddUser("u1");
        c.AddAssistant("a1");
        c.AddUser("u2");
        c.AddAssistant("", new[] { new ToolCall("t1", "echo", "{}") });   //the assistant turn holds only a tool call.
        c.AddToolResult("t1", new Gatto.Core.Tools.ToolResult("res"));

        var ex = Gatto.Repl.Repl.LastTextExchange(c);

        //the last text exchange is u1 to a1, the trailing tool-call turn has no text answer
        Assert.Equal(("u1", "a1"), ex);
    }

    //the reply answered a background end, so the exchange names the end by its head line and keeps its output out of the summary
    [Fact]
    public void LAST_TEXT_EXCHANGE_NAMES_A_BACKGROUND_END_BY_ITS_HEAD_LINE()
    {
        var c = new Conversation("sys");
        c.AddUser("start the build");
        c.AddAssistant("started");
        c.Append(c.BackgroundRecord(1, "background task 1 ended · exit 0 · 3s\nBuild succeeded.", "exit 0", isError: false));
        c.AddAssistant("the build passed");

        Assert.Equal(("background task 1 ended · exit 0 · 3s", "the build passed"), Gatto.Repl.Repl.LastTextExchange(c));
    }

    [Fact]
    public void LastTextExchange_NullWhenNoAssistantText()
    {
        var c = new Conversation("sys");
        c.AddUser("u");
        c.AddAssistant("", new[] { new ToolCall("t1", "echo", "{}") });

        Assert.Null(Gatto.Repl.Repl.LastTextExchange(c));
    }

    [Fact]
    public void LastTextExchange_NullOnEmptyConversation()
    {
        Assert.Null(Gatto.Repl.Repl.LastTextExchange(new Conversation("sys")));
    }

    [Fact]
    public void ShouldOfferCompact_FiresOnce_AtOrAboveThreshold()
    {
        Assert.True(Gatto.Repl.Repl.ShouldOfferCompact(85, 100, alreadyOffered: false));    //exactly the threshold fires.
        Assert.True(Gatto.Repl.Repl.ShouldOfferCompact(90, 100, alreadyOffered: false));
        Assert.False(Gatto.Repl.Repl.ShouldOfferCompact(90, 100, alreadyOffered: true));    //it never fires a second time in one session.
        Assert.False(Gatto.Repl.Repl.ShouldOfferCompact(84, 100, alreadyOffered: false));   //just below the threshold it stays false.
    }

    [Fact]
    public void ShouldOfferCompact_NullOrZeroBudget_NeverFires()
    {
        Assert.False(Gatto.Repl.Repl.ShouldOfferCompact(1_000_000, null, alreadyOffered: false));
        Assert.False(Gatto.Repl.Repl.ShouldOfferCompact(1_000_000, 0, alreadyOffered: false));
    }

    [Fact]
    public void CompactOfferLine_states_what_will_actually_happen()
    {
        //the offer line states the threshold in force and no variant names 90%, elision is age-based
        var armed = Gatto.Repl.Commands.CommandText.CompactOfferLineFor(0.8);
        Assert.Contains("auto-compacts at 80%", armed);
        Assert.DoesNotContain("90%", armed);

        var off = Gatto.Repl.Commands.CommandText.CompactOfferLineFor(null);
        Assert.Contains("/compact", off);
        Assert.Contains("auto-compact is off", off);
        Assert.DoesNotContain("90%", off);
    }

    [Fact]
    public async Task CompactAsync_Rotation_OldFileIntact_NewFileSaved_SystemHasSummaryAndWalk()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "sessions"));
            var sessions = new SessionStore(home, cwd);

            var convo = new Conversation("sys");
            convo.AddUser("build the widget");
            convo.AddAssistant("done, widget built");
            sessions.Save(convo);                                   //save first, CurrentPath is null until the store has written a session file
            var oldPath = sessions.CurrentPath!;
            var oldBytes = File.ReadAllBytes(oldPath);

            var client = new FakeChatClient();
            client.EnqueueTurn(new StreamEvent.TextDelta("SESSION SUMMARY\n\nImmediate next step: go on."), new StreamEvent.Finished("stop", null));
            var compactor = new Compactor(client, "m");

            var newConvo = await Gatto.Repl.Repl.CompactAsync(
                compactor, convo, sessions, () => Composed.Text("FRESH_WALK"), new RecordingObserver(), default);

            Assert.NotNull(newConvo);
            var system = newConvo!.Messages[0].Content!;
            Assert.Equal("system", newConvo.Messages[0].Role);
            Assert.Contains("FRESH_WALK", system);                                     //the recompose callback supplies the new system prompt
            Assert.Contains("SESSION SUMMARY", system);
            Assert.Contains($"## Previous session summary (compacted from {oldPath})", system);
            Assert.Contains("## Last exchange (verbatim)", system);
            Assert.Contains("User: build the widget", system);
            Assert.Contains("Assistant: done, widget built", system);

            Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));
            //two session files exist now
            Assert.Equal(2, Directory.GetFiles(Path.Combine(home, "sessions"), "*.jsonl").Length);
            Assert.NotEqual(oldPath, sessions.CurrentPath);
            //the new file is the same session, so it names the origin's id and the origin's file still projects to it
            var origin = SessionStore.IdentityOf(oldPath)!;
            Assert.Equal(SessionIdentity.Project(Path.GetFileName(oldPath)), origin.Id);
            Assert.Equal(origin, sessions.Identity);
            Assert.Equal(origin, SessionStore.IdentityOf(sessions.CurrentPath!));
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    [Fact]
    public async Task CompactAsync_Failure_LeavesConvoAndFileUnchanged()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "sessions"));
            var sessions = new SessionStore(home, cwd);

            var convo = new Conversation("sys");
            convo.AddUser("q");
            convo.AddAssistant("a");
            sessions.Save(convo);
            var oldPath = sessions.CurrentPath!;
            var oldBytes = File.ReadAllBytes(oldPath);
            var countBefore = convo.Count;

            var client = new FakeChatClient();
            client.EnqueueTurn(new StreamEvent.TextDelta("half"), new StreamEvent.Truncated());   //a truncated turn makes the summary null.
            var obs = new RecordingObserver();

            var newConvo = await Gatto.Repl.Repl.CompactAsync(
                compactor: new Compactor(client, "m"),
                convo: convo, sessions: sessions, recomposeSystem: () => Composed.Text("FRESH"), observer: obs, ct: default);

            Assert.Null(newConvo);                                        //the null tells the caller to abort and keep the current session.
            Assert.Contains(obs.Warnings, w => w.Contains("compact failed"));
            Assert.Equal(countBefore, convo.Count);
            Assert.Equal(oldPath, sessions.CurrentPath);                  //the path still names the old file, StartNew never ran
            Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));
            Assert.Single(Directory.GetFiles(Path.Combine(home, "sessions"), "*.jsonl"));
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    //a refused summary request reads on the /compact line in the server's own words, the way auto-compaction tells it
    [Fact]
    public async Task CompactAsync_failure_line_names_the_servers_reason()
    {
        var client = new FakeChatClient();
        client.EnqueueThrow(new GattoConnectionException("endpoint x: Our servers are currently overloaded."));
        var convo = new Conversation("sys");
        convo.AddUser("q");
        convo.AddAssistant("a");
        var obs = new RecordingObserver();

        Assert.Null(await Gatto.Repl.Repl.CompactAsync(new Compactor(client, "m"), convo, null, () => Composed.Text("FRESH"), obs, default));

        var line = Assert.Single(obs.Warnings, w => w.Contains("compact failed"));
        Assert.Equal("compact failed: the server dropped the request: endpoint x: Our servers are currently overloaded, session unchanged", line);
    }

    [Fact]
    public async Task CompactAsync_stopped_says_stopped()
    {
        using var cts = new CancellationTokenSource();
        var client = new FakeChatClient();
        client.EnqueueThrow(new OperationCanceledException());
        var convo = new Conversation("sys");
        convo.AddUser("q");
        convo.AddAssistant("a");
        var obs = new RecordingObserver();
        cts.Cancel();

        Assert.Null(await Gatto.Repl.Repl.CompactAsync(new Compactor(client, "m"), convo, null, () => Composed.Text("FRESH"), obs, cts.Token));

        Assert.Contains("compact stopped, session unchanged", obs.Warnings);
        Assert.DoesNotContain(obs.Warnings, w => w.Contains("compact failed"));
    }

    //a manual /compact rejection keeps every rejected reply beside the session, and the failure line repeats no path an earlier warning of that compaction named
    [Fact]
    public async Task CompactAsync_rejection_keeps_the_replies_without_repeating_the_path()
    {
        var home = Directory.CreateTempSubdirectory("gatto-home-").FullName;
        var cwd = Directory.CreateTempSubdirectory("gatto-cwd-").FullName;
        try
        {
            var sessions = new SessionStore(home, cwd);
            var convo = new Conversation("sys");
            convo.AddUser("q");
            convo.AddAssistant("a");
            sessions.Save(convo);
            var oldPath = sessions.CurrentPath!;
            var oldBytes = File.ReadAllBytes(oldPath);
            var sent = convo.Messages.ToArray();
            var shape = new RequestShape(Array.Empty<ToolSpec>(), null, null, ReasoningHistory.All, sent, sent);

            var client = new FakeChatClient();
            for (var turn = 0; turn < 3; turn++)   //whole, shortened, once more, each rejected
                client.EnqueueTurn(new StreamEvent.TextDelta(TextCall), new StreamEvent.Finished("stop", null));
            var obs = new RecordingObserver();

            Assert.Null(await Gatto.Repl.Repl.CompactAsync(
                new Compactor(client, "m", shape, keepRejectedIn: sessions), convo, sessions, () => Composed.Text("FRESH"), obs, default));

            var failed = Assert.Single(obs.Warnings, w => w.Contains("compact failed"));
            Assert.DoesNotContain("rejected replies kept at", failed);   //the move to the shortened copy named it first
            var naming = Assert.Single(obs.Warnings, w => w.Contains("rejected replies kept at"));
            Assert.Contains("summarizing a shortened copy", naming);
            var kept = File.ReadAllText(SessionFiles.RejectedText(oldPath));
            Assert.Contains("=== rejected reply beside the whole conversation ===", kept);
            Assert.Contains("=== rejected reply from the shortened copy ===", kept);
            Assert.Contains("=== rejected reply from the shortened copy again ===", kept);
            Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));                              //the session itself is untouched
            Assert.Single(Directory.GetFiles(Path.Combine(home, "sessions"), "*.jsonl"));    //the kept replies are not a session
        }
        finally { Directory.Delete(home, true); Directory.Delete(cwd, true); }
    }

    [Fact]
    public async Task CompactAsync_NullSessions_StillComposesNewConversation()
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null));
        var convo = new Conversation("sys");
        convo.AddUser("q");
        convo.AddAssistant("a");

        var newConvo = await Gatto.Repl.Repl.CompactAsync(
            new Compactor(client, "m"), convo, sessions: null, () => Composed.Text("FRESH"), new RecordingObserver(), default);

        Assert.NotNull(newConvo);
        Assert.Contains(Summary, newConvo!.Messages[0].Content!);
    }

    private static ChatMessage Sys(string t) => new("system", t);
    private static ChatMessage User(string t) => new("user", t);
    private static ChatMessage Asst(string t, params ToolCall[] calls) =>
        new("assistant", t, calls.Length > 0 ? calls : null);
    private static ChatMessage Tool(string id, string t) => new("tool", t, ToolCallId: id);
    private static ToolCall Call(string id) => new(id, "read_file", "{}");

    [Fact]
    public void Shape_NoOp_WhenUnderFitsThreshold()
    {
        var msgs = new[] { Sys("s"), User("hello") };                       //a conversation that easily fits the window.
        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 65536, ratio: 1.0);
        Assert.Same(msgs, shaped);                                          //the same reference returns, so nothing is reallocated.
    }

    [Fact]
    public void Shape_ElidesCurrentTurnToolResults_NoProtectedRegion()
    {
        //results from the current turn are elided too, there is no protected region
        var big = new string('x', 40_000);
        var msgs = new[] { Sys("s"), User("go"),
            Asst("", Call("a")), Tool("a", big),
            Asst("", Call("b")), Tool("b", big) };
        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 10_000, ratio: 1.0);
        Assert.All(shaped.Where(m => m.Role == "tool"),
            m => Assert.Contains("[elided:", m.Content));
    }

    //the summarizer sees the head of every result it cannot fit, so the first line of a file can reach the summary
    [Fact]
    public void Shape_keeps_the_head_of_each_result_it_cuts()
    {
        var body = (string marker) => marker + "\n" + string.Join("\n", Enumerable.Range(0, 2_000).Select(i => $"filler line {i}"));
        var msgs = new[] { Sys("s"), User("go"),
            Asst("", Call("a")), Tool("a", body("ALPHA")),
            Asst("", Call("b")), Tool("b", body("BRAVO")) };
        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 4_000, ratio: 1.0);
        var results = shaped.Where(m => m.Role == "tool").Select(m => m.Content!).ToList();

        Assert.Equal(2, results.Count);
        Assert.StartsWith("ALPHA\nfiller line 0", results[0]);
        Assert.StartsWith("BRAVO\nfiller line 0", results[1]);
        Assert.All(results, r => Assert.Contains("[elided: tool result, ", r));
    }

    //a short result read early, a brief among them, stays whole while cutting the long ones is enough
    [Fact]
    public void A_SHORT_RESULT_STAYS_WHOLE_WHILE_THE_LONG_ONES_CAN_BE_CUT()
    {
        var brief = "BRIEF " + new string('b', 460);
        var big = "DOC\n" + string.Join("\n", Enumerable.Range(0, 2_000).Select(i => $"filler line {i}"));
        var msgs = new[] { Sys("s"), User("go"),
            Asst("", Call("r")), Tool("r", brief),
            Asst("", Call("a")), Tool("a", big),
            Asst("", Call("b")), Tool("b", big) };

        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 4_000, ratio: 1.0);
        var results = shaped.Where(m => m.Role == "tool").Select(m => m.Content!).ToList();

        Assert.Equal(brief, results[0]);
        Assert.All(results.Skip(1), r => Assert.Contains("[elided: tool result, ", r));
        Assert.True(ContextBudget.Estimate(shaped) <= 4_000 * Compactor.TargetFraction);
    }

    //when the long results are not enough the short ones are cut too, oldest first, before any message is dropped
    [Fact]
    public void SHORT_RESULTS_ARE_CUT_BEFORE_A_MESSAGE_IS_DROPPED()
    {
        var small = new string('s', 1_000);
        var msgs = Enumerable.Range(0, 40)
            .SelectMany(i => new[] { Asst("", Call($"c{i}")), Tool($"c{i}", small) })
            .Prepend(User("go")).Prepend(Sys("s")).ToArray();

        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 10_000, ratio: 1.0);
        var results = shaped.Where(m => m.Role == "tool").Select(m => m.Content!).ToList();

        Assert.Equal(msgs.Length, shaped.Count);
        Assert.StartsWith("[elided: tool result, 1000 chars", results[0]);
        Assert.Equal(small, results[^1]);
        Assert.True(ContextBudget.Estimate(shaped) <= 10_000 * Compactor.TargetFraction);
    }

    [Fact]
    public void Shape_ResultUnderTarget_On114PercentInput()
    {
        var big = new string('x', 30_000);
        var msgs = Enumerable.Range(0, 10)
            .SelectMany(i => new[] { Asst("", Call($"c{i}")), Tool($"c{i}", big) })
            .Prepend(User("go")).Prepend(Sys("s")).ToArray();               //the input is about 75k tokens against a 65k window
        var shaped = Compactor.ShapeForSummary(msgs, 65_536, 1.0);
        Assert.True(ContextBudget.Estimate(shaped) <= 65_536 * Compactor.TargetFraction);
    }

    [Fact]
    public void SuppressionAddendum_WrapsIndexText_AndIsNullWhenThereIsNothingToFeed()
    {
        Assert.Null(Compactor.SuppressionAddendum(new MemoryIndex.LoadResult(null, 0)));
        //an empty index means no whole line fit the cap, the addendum would be about nothing
        Assert.Null(Compactor.SuppressionAddendum(new MemoryIndex.LoadResult("", 3)));

        var a = Compactor.SuppressionAddendum(new MemoryIndex.LoadResult("- nginx binds 127.0.0.1", 0));
        Assert.NotNull(a);
        Assert.Contains("already saved in project memory", a);
        Assert.Contains("- nginx binds 127.0.0.1", a);
        Assert.Contains(MemoryPiggyback.Heading, a);   //the section is named through the constant, so it cannot drift.
    }

    [Fact]
    public async Task Summarize_AppendsDoNotRepeat_AfterTheTemplate()
    {
        var convo = new Conversation("s");
        convo.AddUser("go");
        var client = new ScriptedClient((_, _) =>
            new StreamEvent[] { new StreamEvent.TextDelta(Summary), new StreamEvent.Finished("stop", null) });
        var addendum = Compactor.SuppressionAddendum(new MemoryIndex.LoadResult("- fact one", 0))!;

        await new Compactor(client, "m").SummarizeAsync(
            convo, new NullObserver(), CancellationToken.None, doNotRepeat: addendum);

        var prompt = client.Requests[0].Messages[^1].Content!;
        Assert.StartsWith(Compactor.TemplatePromptForTests, prompt, StringComparison.Ordinal);  //the template stays unchanged at the prompt's start.
        Assert.EndsWith(addendum, prompt, StringComparison.Ordinal);                            //and the addendum comes last.
    }

    [Fact]
    public void Shape_CountsTheRealPromptLength_NotJustTheTemplate()
    {
        //a template-only count under-fires shaping and the request overflows onto the harsh retry
        const int window = 8_000;
        var msgTokens = (int)(window * Compactor.FitsFraction) - Compactor.TemplatePromptLengthForTests / 4 - 10;
        var msgs = new[] { Sys("s"), User(new string('x', msgTokens * 4)) };

        Assert.Same(msgs, Compactor.ShapeForSummary(msgs, window, ratio: 1.0,
            promptChars: Compactor.TemplatePromptLengthForTests));
        Assert.NotSame(msgs, Compactor.ShapeForSummary(msgs, window, ratio: 1.0,
            promptChars: Compactor.TemplatePromptLengthForTests + 4_000));
    }

    [Fact]
    public void HarshShape_CountsTheRealPromptLength_NotJustTheTemplate()
    {
        //the retry composes the same prompt, a template-only measure overflows here too
        const int window = 8_000;
        var perMsgTokens = (int)(window * Compactor.HarshFraction) / 2;
        var msgs = new[] { Sys("s"), User(new string('x', perMsgTokens * 4)), User("keep me") };

        var atTemplate = Compactor.HarshShape(msgs, window, ratio: 1.0,
            promptChars: Compactor.TemplatePromptLengthForTests);
        var withAddendum = Compactor.HarshShape(msgs, window, ratio: 1.0,
            promptChars: Compactor.TemplatePromptLengthForTests + 20_000);
        Assert.True(withAddendum.Count <= atTemplate.Count);   //a longer prompt can only tighten the kept suffix.
        Assert.True(withAddendum.Count < atTemplate.Count);    //at this size the tightening must actually happen.
    }

    [Fact]
    public void Shape_RatioScalesTheMeasure()
    {
        //the estimate fits at ratio 1.0 and needs shaping at 2.0.
        var msgs = new[] { Sys("s"), User("go"), Asst("", Call("a")), Tool("a", new string('x', 120_000)) };
        Assert.Same(msgs, Compactor.ShapeForSummary(msgs, 65_536, ratio: 1.0));
        Assert.NotSame(msgs, Compactor.ShapeForSummary(msgs, 65_536, ratio: 2.0));
    }

    [Fact]
    public void Shape_DropsWholeMessages_OnlyAfterAllToolResultsElided_AdjacencyKept()
    {
        //when elision alone is not enough, the oldest whole messages drop. a tool call and its results always drop together
        var wall = new string('x', 60_000);
        var msgs = new[] { Sys("s"),
            User(wall), Asst(wall), User(wall), Asst("", Call("a")), Tool("a", wall),
            User("latest question") };
        var shaped = Compactor.ShapeForSummary(msgs, 20_000, 1.0);
        Assert.True(ContextBudget.Estimate(shaped) <= 20_000 * Compactor.TargetFraction);
        AssertAdjacency(shaped);
        Assert.Equal("system", shaped[0].Role);
    }

    [Fact]
    public void Shape_PreservesToolCallNameAndPath_WhenShrinkingWriteFileArgs()
    {
        //a write_file body sits in the tool-call arguments, where result elision never looks. the shrink pass stubs the body and keeps the name and path
        var writeArgs = "{\"path\":\"foo.ps1\",\"content\":\"" + new string('x', 6000) + "\"}";
        var msgs = new[]
        {
            Sys("s"),
            User("create a script"),
            Asst("", new ToolCall("w", "write_file", writeArgs)),
            Tool("w", "wrote foo.ps1"),
            User("latest question"),
        };
        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 2_000, ratio: 1.0);

        var writeCall = shaped.SelectMany(m => m.ToolCalls ?? Array.Empty<ToolCall>())
            .FirstOrDefault(c => c.Name == "write_file");
        Assert.NotNull(writeCall);                              //the tool call itself survives.
        Assert.Contains("foo.ps1", writeCall!.ArgumentsJson);    //the file path remains.
        Assert.Contains("[elided:", writeCall.ArgumentsJson);    //the body is replaced by a stub
        Assert.True(ContextBudget.Estimate(shaped) <= 2_000 * Compactor.TargetFraction);
        AssertAdjacency(shaped);
    }

    //the cut backs off one char when a surrogate pair straddles it (a lone high surrogate breaks the serialized request)
    [Fact]
    public void Shape_HeadTruncate_NeverSplitsASurrogatePair()
    {
        //a json string is not an object, ShrinkArgs head-truncates it. the emoji pair straddles the 200-char cut exactly
        var args = "\"" + new string('a', 198) + "🐱" + new string('b', 6000) + "\"";
        var msgs = new[]
        {
            Sys("s"),
            User("run it"),
            Asst("", new ToolCall("c", "custom_tool", args)),
            Tool("c", "ok"),
            User("latest question"),
        };
        var shaped = Compactor.ShapeForSummary(msgs, windowTokens: 2_000, ratio: 1.0);

        var call = shaped.SelectMany(m => m.ToolCalls ?? Array.Empty<ToolCall>())
            .FirstOrDefault(c => c.Name == "custom_tool");
        Assert.NotNull(call);
        Assert.All(call!.ArgumentsJson, ch => Assert.False(char.IsSurrogate(ch)));
    }

    [Fact]
    public void HarshShape_KeepsSystemAndLastUser_Under25Percent()
    {
        var wall = new string('x', 40_000);
        var msgs = new[] { Sys("s"), User(wall), Asst(wall), User("the actual task"),
            Asst("", Call("a")), Tool("a", wall) };
        var shaped = Compactor.HarshShape(msgs, 20_000, 1.0);
        Assert.True(ContextBudget.Estimate(shaped) <= 20_000 * Compactor.HarshFraction
            + 64); //the 64 slack covers the elision stubs that shaping adds.
        Assert.Equal("system", shaped[0].Role);
        Assert.Contains(shaped, m => m.Role == "user" && m.Content == "the actual task");
        Assert.NotEqual("tool", shaped.SkipWhile(m => m.Role == "system").First().Role);
        AssertAdjacency(shaped);
    }

    //the last user message always stays, so an end's output would ride the harsh retry whole
    [Fact]
    public void HARSH_SHAPE_KEEPS_A_LAST_BACKGROUND_END_AS_ITS_HEAD_LINE_ALONE()
    {
        var wall = new string('x', 40_000);
        var end = new ChatMessage("user", "background task 1 ended · exit 0 · 9s\n" + wall, Gloss: "exit 0", Background: 1);
        var msgs = new[] { Sys("s"), User("start the build"), Asst("started"), end };

        var shaped = Compactor.HarshShape(msgs, 20_000, 1.0);

        var kept = Assert.Single(shaped, m => m.Background is not null);
        Assert.Equal("background task 1 ended · exit 0 · 9s", kept.Content);
        Assert.DoesNotContain(shaped, m => m.Content?.Contains(wall) == true);
    }

    [Fact]
    public void THE_CONTINUATION_OF_A_TURN_AN_END_STARTED_CARRIES_ITS_HEAD_LINE_AND_NO_IMAGE()
    {
        var convo = new Conversation("sys");
        convo.AddUser("look at this", [new ImageRef(@"C:\shot.png", 10, "abc", "image/png")]);
        convo.AddAssistant("ok");
        var end = convo.BackgroundRecord(1, "background task 1 ended · exit 2 · 3s\nthe output", "exit 2", isError: true);
        convo.Append(end);

        var (result, _) = Compactor.RebuildMidTurn("summary", convo, new TurnSoFar(AgentLoop.PromptOf(end), [], end.Images), new NullObserver(),
            null, () => new ComposedSystem("sys", null), "·");

        var prompt = Assert.Single(result.Messages);
        Assert.Contains("background task 1 ended · exit 2 · 3s", prompt.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("the output", prompt.Content, StringComparison.Ordinal);
        Assert.Null(prompt.Images);
    }

    private sealed class WarningObserver : ITurnObserver
    {
        public List<string> Warnings = new();
        public void OnTextDelta(string text) { }
        public void OnReasoningDelta(string text) { }
        public void OnToolCallStart(ToolCall call) { }
        public void OnToolResult(ToolCall call, ToolResult result) { }
        public void OnWarning(string message) => Warnings.Add(message);
        public void OnUsage(Usage usage) { }
    }

    [Fact]
    public void AFTER_A_DELIVERY_THE_TURN_CARRIES_ITS_OWN_IMAGE_AND_THE_DELIVERED_TEXT_VERBATIM()
    {
        var shot = new ImageRef(@"C:\shot.png", 10, "abc", "image/png");
        var convo = new Conversation("sys");
        convo.AddUser("what is wrong in this screenshot", [shot]);
        convo.AddAssistant("", [new ToolCall("c1", "read_file", "{}")]);
        convo.AddToolResult("c1", new ToolResult("file text"));
        convo.AddUser("and say \"why\" in one line");
        var obs = new WarningObserver();

        var (result, _) = Compactor.RebuildMidTurn("summary", convo,
            new TurnSoFar("what is wrong in this screenshot", ["and say \"why\" in one line"], [shot]), obs,
            null, () => new ComposedSystem("sys", null), "·");

        var prompt = Assert.Single(result.Messages);
        Assert.Equal([shot], prompt.Images);
        Assert.Equal(["1 carried forward"], obs.Warnings);
        Assert.Contains("\"\"\"\nand say \"why\" in one line\n\"\"\"", prompt.Content, StringComparison.Ordinal);
        Assert.True(prompt.Content!.IndexOf("what is wrong", StringComparison.Ordinal) < prompt.Content.IndexOf("and say", StringComparison.Ordinal));
        Assert.EndsWith(Compactor.ContinuationDirective, prompt.Content, StringComparison.Ordinal);
    }

    //both directives and the three labels typed out whole, so an edit to the pieces they are built from cannot move a character unseen
    private const string DirectiveWithoutReads =
        "[Session was compacted mid-task. The summary in the system context is authoritative: facts, "
        + "file contents, and findings recorded there are already established \u2014 do not re-read files or "
        + "re-explore to reconfirm them. Continue directly with the summary's \"Immediate next step\".]";
    private const string DirectiveAfterReads =
        "[Session was compacted mid-task. The summary in the system context is authoritative: facts, "
        + "file contents, and findings recorded there are already established \u2014 do not re-read or "
        + "re-explore to reconfirm them. When the summary does not hold what you need from a file listed above, "
        + "read that file again. Continue directly with the summary's \"Immediate next step\".]";
    private const string RequestLabel = "Original request (context \u2014 already in progress; do NOT start it over):\n";
    private const string DeliveredLabel = "Sent while it ran (context \u2014 already delivered):\n";
    private const string ReadLabel = "Files read before this compaction (context: their contents are no longer in the conversation):\n";

    private static string Quoted(string text) => "\"\"\"\n" + text + "\n\"\"\"\n\n";
    private static string WithoutList => RequestLabel + Quoted("go on") + DirectiveWithoutReads;
    private static string WithList(params string[] paths) =>
        RequestLabel + Quoted("go on") + ReadLabel + Quoted(string.Join("\n", paths)) + DirectiveAfterReads;
    private static string PathArg(string path) => JsonSerializer.Serialize(new { path });

    private static Conversation Started()
    {
        var convo = new Conversation("sys");
        convo.AddUser("go on");
        return convo;
    }

    //one read_file round: the call with its arguments as given, then its result
    private static void AddRead(Conversation convo, string id, string argumentsJson, bool failed = false)
    {
        convo.AddAssistant("", [new ToolCall(id, "read_file", argumentsJson)]);
        convo.AddToolResult(id, new ToolResult(failed ? "file not found" : "the file's text", IsError: failed));
    }

    //the user message the real rebuild writes for a conversation
    private static string Rebuilt(Conversation convo, params string[] delivered) =>
        Assert.Single(Compactor.RebuildMidTurn("summary", convo, new TurnSoFar("go on", delivered, null), new NullObserver(),
            null, () => new ComposedSystem("sys", null), ".").Result.Messages).Content!;

    [Fact]
    public void WITH_NO_FILE_READ_THE_REBUILT_MESSAGE_HOLDS_NO_LIST_AND_FORBIDS_RE_READING()
    {
        var convo = Started();
        convo.AddAssistant("", [new ToolCall("c1", "grep", "{\"pattern\":\"x\"}")]);
        convo.AddToolResult("c1", new ToolResult("docs/request.md:1: x"));

        Assert.Equal(WithoutList, Rebuilt(convo));
        Assert.Equal(RequestLabel + Quoted("go on") + DeliveredLabel + Quoted("also this") + DirectiveWithoutReads, Rebuilt(convo, "also this"));
        Assert.Equal(DirectiveWithoutReads, Compactor.ContinuationDirective);
    }

    [Fact]
    public void THE_LIST_SITS_AFTER_THE_LAST_DELIVERED_MESSAGE_AND_BEFORE_THE_DIRECTIVE()
    {
        Assert.Equal(
            RequestLabel + Quoted("go on") + DeliveredLabel + Quoted("first") + DeliveredLabel + Quoted("second")
            + ReadLabel + Quoted("docs/request.md\nsrc/Loop.cs") + DirectiveAfterReads,
            Compactor.BuildContinuationPrompt("go on", ["first", "second"], ["docs/request.md", "src/Loop.cs"]));
        Assert.Equal(WithoutList, Compactor.BuildContinuationPrompt("go on", read: []));
    }

    [Fact]
    public void THE_DIRECTIVE_AFTER_A_LIST_ALLOWS_READING_A_LISTED_FILE_AGAIN()
    {
        var d = Compactor.ContinuationDirectiveAfterReads;

        Assert.Equal(DirectiveAfterReads, d);
        Assert.Contains("Immediate next step", d, StringComparison.Ordinal);
        Assert.Contains("authoritative", d, StringComparison.Ordinal);
        Assert.Contains("read that file again", d, StringComparison.Ordinal);
        Assert.DoesNotContain("do not re-read files", d, StringComparison.Ordinal);
    }

    [Fact]
    public void TWO_FILES_READ_ARE_LISTED_IN_READ_ORDER_AS_THE_MODEL_WROTE_THEM()
    {
        var convo = Started();
        AddRead(convo, "c1", PathArg("docs/request.md"));
        AddRead(convo, "c2", PathArg(@"C:\work\src\Loop.cs"));

        Assert.Equal(WithList("docs/request.md", @"C:\work\src\Loop.cs"), Rebuilt(convo));
    }

    [Fact]
    public void A_FILE_READ_TWICE_IS_LISTED_ONCE_IN_ITS_FIRST_SPELLING()
    {
        var convo = Started();
        AddRead(convo, "c1", PathArg("Docs/Request.md"));
        AddRead(convo, "c2", PathArg("src/Loop.cs"));
        AddRead(convo, "c3", PathArg("docs/request.md"));

        Assert.Equal(WithList("Docs/Request.md", "src/Loop.cs"), Rebuilt(convo));
    }

    [Fact]
    public void A_READ_THAT_FAILED_IS_NOT_LISTED()
    {
        var convo = Started();
        AddRead(convo, "c1", PathArg("missing.md"), failed: true);
        Assert.Equal(WithoutList, Rebuilt(convo));

        AddRead(convo, "c2", PathArg("docs/request.md"));
        Assert.Equal(WithList("docs/request.md"), Rebuilt(convo));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"path\":")]
    [InlineData("{}")]
    [InlineData("{\"path\":7}")]
    [InlineData("{\"path\":\"\"}")]
    [InlineData("[\"docs/request.md\"]")]
    [InlineData("{\"path\":\"docs/re\\nquest.md\"}")]
    [InlineData("{\"path\":\"docs/request.md\\r\"}")]
    public void A_READ_WHOSE_ARGUMENTS_NAME_NO_USABLE_PATH_IS_SKIPPED(string argumentsJson)
    {
        var convo = Started();
        AddRead(convo, "c1", argumentsJson);
        Assert.Equal(WithoutList, Rebuilt(convo));

        AddRead(convo, "c2", PathArg("docs/request.md"));
        Assert.Equal(WithList("docs/request.md"), Rebuilt(convo));
    }

    [Fact]
    public void A_PATH_NAMED_ONLY_IN_AN_EARLIER_REBUILT_MESSAGE_IS_NOT_CARRIED()
    {
        var convo = new Conversation("sys");
        convo.AddUser(WithList("docs/request.md"));
        convo.AddAssistant("done");

        Assert.Equal(WithoutList, Rebuilt(convo));
    }

    [Fact]
    public void A_RESULT_ANSWERS_THE_NEWEST_CALL_THAT_HOLDS_ITS_ID()
    {
        var kept = Started();
        AddRead(kept, "c1", PathArg("first.md"));
        AddRead(kept, "c1", PathArg("second.md"), failed: true);
        Assert.Equal(WithList("first.md"), Rebuilt(kept));

        var later = Started();
        AddRead(later, "c1", PathArg("first.md"), failed: true);
        AddRead(later, "c1", PathArg("second.md"));
        Assert.Equal(WithList("second.md"), Rebuilt(later));
    }

    //rebuilds through the real rebuild and keeps what each compaction was told
    private sealed class RebuildingHandler(Conversation convo) : ICompactionHandler
    {
        public List<TurnSoFar> Told = new();
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, string currentUserPrompt, ITurnObserver observer, CancellationToken ct) =>
            throw new InvalidOperationException("the loop asked with the prompt alone");
        public Task<CompactionResult?> CompactAsync(CompactionReason reason, TurnSoFar turn, ITurnObserver observer, long traceParent, CancellationToken ct)
        {
            Told.Add(turn);
            var (result, _) = Compactor.RebuildMidTurn("summary", convo, turn, observer, null, () => new ComposedSystem("sys", null), "·");
            return Task.FromResult<CompactionResult?>(result);
        }
    }

    [Fact]
    public async Task TWO_COMPACTIONS_IN_ONE_TURN_WITH_A_DELIVERY_BEFORE_EACH_HOLD_BOTH_TEXTS()
    {
        var shot = new ImageRef(@"C:\shot.png", 10, "abc", "image/png");
        var convo = new Conversation("sys");
        var handler = new RebuildingHandler(convo);
        var client = new FakeChatClient();
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, new HookBus(), new TestToolContext(Path.GetTempPath()), "m", compaction: handler);
        static StreamEvent[] Call(string id) => [new StreamEvent.ToolCallReady(new ToolCall(id, "echo", "{\"msg\":\"yo\"}")), new StreamEvent.Finished("tool_calls", null)];
        client.EnqueueTurn(Call("c1"));
        client.EnqueueThrow(new GattoContextOverflowException("over", null, null));
        client.EnqueueTurn(Call("c2"));
        client.EnqueueThrow(new GattoContextOverflowException("over again", null, null));
        client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var queued = new Queue<string[]>([["first"], ["second"]]);

        await loop.RunTurnAsync(convo, "look at it", new NullObserver(), default, images: [shot],
            takeQueued: () => queued.Count > 0 ? [.. queued.Dequeue().Select(x => new QueuedInput(x))] : []);

        Assert.Equal([["first"], ["first", "second"]], handler.Told.Select(t => t.Delivered.ToArray()));
        Assert.All(handler.Told, t => Assert.Equal("look at it", t.Prompt));
        Assert.All(handler.Told, t => Assert.Equal([shot], t.Images!));
        var continuation = convo.Messages[1].Content!;
        Assert.Equal(1, CountOf(continuation, "\nfirst\n"));
        Assert.Equal(1, CountOf(continuation, "\nsecond\n"));
    }

    private static int CountOf(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void HarshShape_NoSystemMessage_SingleNonUserMessage_NotEmpty()
    {
        //index 0 must stay reachable when no system message exists, or a solo non-user message shapes to empty.
        var msgs = new ChatMessage[] { new("assistant", "solo reply") };
        var shaped = Compactor.HarshShape(msgs, 20_000, 1.0);
        Assert.NotEmpty(shaped);
        Assert.Equal("solo reply", shaped[0].Content);
    }

    [Fact]
    public void HarshShape_AsymmetricBoundary_DropsAssistantAndToolTogether()
    {
        //the tool result fits alone but its assistant is oversized, and the pair drops together
        var toolSmall = new string('x', 4_000);
        var assistantHuge = new string('x', 60_000);
        var msgs = new[] { Sys("s"), User("the actual task"), Asst(assistantHuge, Call("a")), Tool("a", toolSmall) };
        var shaped = Compactor.HarshShape(msgs, 20_000, 1.0);
        AssertAdjacency(shaped);
        Assert.DoesNotContain(shaped, m => m.Role == "tool");
        Assert.DoesNotContain(shaped, m => m.ToolCalls is not null);
        Assert.Contains(shaped, m => m.Role == "user" && m.Content == "the actual task");
    }

    [Fact]
    public void HarshShape_RatioScalesTheMeasure()
    {
        //the same messages survive at ratio 1.0 and need trimming at ratio 2.0
        var msgs = new[] { Sys("s"), User("go"), Asst("", Call("a")), Tool("a", new string('x', 15_000)) };
        var full = Compactor.HarshShape(msgs, 20_000, ratio: 1.0);
        var shapedHigh = Compactor.HarshShape(msgs, 20_000, ratio: 2.0);
        Assert.Equal(msgs.Length, full.Count);
        Assert.True(shapedHigh.Count < msgs.Length);
    }

    [Fact]
    public void HarshShape_NonPositiveWindow_ReturnsSystemAndLastUserOnly()
    {
        var msgs = new[] { Sys("s"), User("u1"), Asst("a1"), User("last user") };
        var shaped = Compactor.HarshShape(msgs, windowTokens: 0, ratio: 1.0);
        Assert.Equal(2, shaped.Count);
        Assert.Equal("system", shaped[0].Role);
        Assert.Equal("user", shaped[1].Role);
        Assert.Equal("last user", shaped[1].Content);
    }

    //each surviving tool result needs its tool_calls message earlier, and each tool_calls needs every id answered later
    private static void AssertAdjacency(IReadOnlyList<ChatMessage> msgs)
    {
        for (var i = 0; i < msgs.Count; i++)
        {
            if (msgs[i].Role == "tool")
            {
                Assert.True(i > 0, "tool result at index 0");
                var prev = msgs.Take(i).LastOrDefault(m => m.ToolCalls is not null);
                Assert.NotNull(prev);
                Assert.Contains(prev!.ToolCalls!, c => c.Id == msgs[i].ToolCallId);
            }
            if (msgs[i].ToolCalls is { } calls)
            {
                var later = msgs.Skip(i + 1).ToList();
                foreach (var c in calls)
                    Assert.Contains(later, m => m.Role == "tool" && m.ToolCallId == c.Id);
            }
        }
    }

    [Fact]
    public async Task Summary_is_stripped_before_it_enters_the_prefix()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"content\":\"<|tool_calls_section_begin|>## Summary\\nfacts\\nImmediate next step: go.\"}"),
            Chunk("{}", "stop"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var observer = new RecordingObserver();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), observer, default);

        Assert.Equal("## Summary\nfacts\nImmediate next step: go.", summary);
        Assert.DoesNotContain("<|", observer.Reasoning);                     //the summary streams to the screen stripped
        Assert.Contains("removed a stray <|tool_calls_section_begin|> from m's compaction summary", observer.Warnings);
    }

    //the compactor's own thinking reaches the screen stripped too, a token split across two chunks included, and the notice names that channel
    [Fact]
    public async Task Compaction_reasoning_is_stripped_on_the_stream_and_named_in_the_notice()
    {
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"reasoning_content\":\"weighing the facts <|tool_calls\"}"),
            Chunk("{\"reasoning_content\":\"_section_begin|> done\"}"),
            Chunk("{\"content\":\"## Summary\\nfacts\\nImmediate next step: go.\"}"),
            Chunk("{}", "stop"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));
        var observer = new RecordingObserver();

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), observer, default);

        Assert.Equal("## Summary\nfacts\nImmediate next step: go.", summary);
        Assert.DoesNotContain("<|", observer.Reasoning);
        Assert.Contains("weighing the facts ", observer.Reasoning);
        Assert.Contains(" done", observer.Reasoning);
        Assert.Contains("removed a stray <|tool_calls_section_begin|> from m's compaction reasoning", observer.Warnings);
    }

    [Fact]
    public async Task All_pollution_summary_aborts_via_the_existing_null_path()
    {
        //a summary of only delimiters is not a summary. it takes the existing null abort, loop and Repl state stay untouched
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"content\":\"<|tool_calls_section_end|>\"}"), Chunk("{}", "stop"), "data: [DONE]\n\n",
        }));
        var client = new OpenAiCompatClient(new HttpClient(), "local", new EndpointConfig(server.BaseUrl));

        var summary = await new Compactor(client, "m").SummarizeAsync(SmallConvo(), new RecordingObserver(), default);

        Assert.Null(summary);
    }

}

//records each delta by observer channel, the summary text streams on the reasoning channel
public sealed class ReasoningRecorder : ITurnObserver
{
    public string Reasoning = "";
    public string Text = "";
    public void OnTextDelta(string t) => Text += t;
    public void OnReasoningDelta(string t) => Reasoning += t;
    public void OnToolCallStart(ToolCall c) { }
    public void OnToolResult(ToolCall c, Gatto.Core.Tools.ToolResult r) { }
    public void OnWarning(string m) { }
    public void OnUsage(Usage u) { }
}
