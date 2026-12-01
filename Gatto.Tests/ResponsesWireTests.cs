using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

public class ResponsesWireTests
{
    private static OpenAiCompatClient Client(FakeOpenAiServer s, EndpointConfig? endpoint = null) =>
        new(new HttpClient(), "t", endpoint ?? new EndpointConfig(s.BaseUrl, Wire: Wire.Responses));

    private static ChatRequest Req() => new("model-a", new[] { new ChatMessage("system", "be brief"), new ChatMessage("user", "hi") });

    private static async Task<List<StreamEvent>> Collect(IChatClient c, ChatRequest? req = null)
    {
        var events = new List<StreamEvent>();
        await foreach (var e in c.StreamAsync(req ?? Req())) events.Add(e);
        return events;
    }

    private static async Task<List<StreamEvent>> Run(FakeResponse response)
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(response);
        return await Collect(Client(s));
    }

    private static string Text(IEnumerable<StreamEvent> events) => string.Concat(events.OfType<StreamEvent.TextDelta>().Select(t => t.Text));

    private static List<JsonElement> Items(StreamEvent.Finished f) => JsonDocument.Parse(f.Items!).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    [Fact]
    public async Task Posts_to_responses()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.Pong());
        await Collect(Client(s));
        Assert.Equal("/responses", s.LastRequestPath);
        Assert.True(s.LastRequestBody!.Value.TryGetProperty("input", out _));
        Assert.False(s.LastRequestBody!.Value.TryGetProperty("messages", out _));
    }

    [Fact]
    public async Task Pong_is_text_and_stop()
    {
        var events = await Run(ResponsesStreams.Pong());
        Assert.Equal("pong", Text(events));
        var f = Assert.IsType<StreamEvent.Finished>(events[^1]);
        Assert.Equal("stop", f.FinishReason);
        Assert.Equal("final_answer", Items(f).Single().GetProperty("phase").GetString());
    }

    [Fact]
    public async Task One_call_without_reasoning()
    {
        var events = await Run(ResponsesStreams.OneCall());
        var call = events.OfType<StreamEvent.ToolCallReady>().Single().Call;
        Assert.Equal(new ToolCall("call-1", "read_file", "{\"path\":\"notes.txt\"}"), call);
        Assert.Equal("tool_calls", events.OfType<StreamEvent.Finished>().Single().FinishReason);
    }

    [Fact]
    public async Task Split_sentence_concatenates_exactly() =>
        Assert.Equal("17 × 23 = **391**.", Text(await Run(ResponsesStreams.SplitSentence())));

    [Fact]
    public async Task Summary_is_reasoning_delta_and_item_is_kept()
    {
        var events = await Run(ResponsesStreams.SummaryAndReasoning());
        Assert.Equal("**Checking factors**", string.Concat(events.OfType<StreamEvent.ReasoningDelta>().Select(r => r.Text)));
        var items = Items(events.OfType<StreamEvent.Finished>().Single());
        Assert.Equal("reasoning", items[0].GetProperty("type").GetString());
        Assert.Equal("ciphertext-done-rs-1", items[0].GetProperty("encrypted_content").GetString());
        Assert.Equal("**Checking factors**", items[0].GetProperty("summary")[0].GetProperty("text").GetString());
        Assert.False(items[0].TryGetProperty("status", out _));
        Assert.Equal("message", items[1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task Reasoning_without_summary_is_kept()
    {
        var events = await Run(ResponsesStreams.ReasoningNoSummary());
        Assert.Empty(events.OfType<StreamEvent.ReasoningDelta>());
        Assert.Equal("reasoning", Items(events.OfType<StreamEvent.Finished>().Single())[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task Two_calls_by_output_index()
    {
        var events = await Run(ResponsesStreams.TwoCalls());
        var calls = events.OfType<StreamEvent.ToolCallReady>().Select(r => r.Call).ToList();
        Assert.Equal(new[] { "call-1", "call-2" }, calls.Select(c => c.Id));
        Assert.Equal(new[] { "{\"path\": \"a.txt\"}", "{\"path\": \"b.txt\"}" }, calls.Select(c => c.ArgumentsJson));
        var f = events.OfType<StreamEvent.Finished>().Single();
        Assert.Equal("tool_calls", f.FinishReason);
        Assert.Equal(new[] { "reasoning", "function_call", "function_call" }, Items(f).Select(i => i.GetProperty("type").GetString()));
        Assert.Equal(new[] { 1, 2 }, events.OfType<StreamEvent.ToolCallDelta>().Select(d => d.Index).Distinct());
    }

    [Fact]
    public async Task Commentary_then_call_keeps_phase()
    {
        var events = await Run(ResponsesStreams.CommentaryThenCall());
        Assert.Equal("I’m about to read `notes.txt`.", Text(events));
        var items = Items(events.OfType<StreamEvent.Finished>().Single());
        Assert.Equal("commentary", items[0].GetProperty("phase").GetString());
        Assert.Equal("call-1", items[1].GetProperty("call_id").GetString());
    }

    [Fact]
    public async Task Failure_before_output_throws_with_the_provider_sentence()
    {
        var ex = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Run(ResponsesStreams.FailedBeforeOutput()));
        Assert.Equal("endpoint t: the provider is busy", ex.Message);
    }

    [Fact]
    public async Task Failure_after_output_is_truncated_with_the_sentence()
    {
        var events = await Run(ResponsesStreams.FailedAfterOutput());
        Assert.Equal("par", Text(events));
        Assert.Equal("endpoint t: the provider is busy", Assert.IsType<StreamEvent.Truncated>(events[^1]).Said);
        Assert.DoesNotContain(events, e => e is StreamEvent.Finished);
    }

    [Fact]
    public async Task Failure_sentence_is_cut_and_has_a_fallback()
    {
        var longOne = await Assert.ThrowsAsync<GattoHttpStatusException>(() =>
            Run(ResponsesStreams.FailedWith("{\"message\":\"" + new string('a', 300) + "\"}")));
        Assert.Equal("endpoint t: " + new string('a', 200) + "...", longOne.Message);
        var bare = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Run(ResponsesStreams.FailedWith("{\"code\":7}")));
        Assert.StartsWith("endpoint t: ", bare.Message);
    }

    [Fact]
    public async Task Down_message_on_this_wire()
    {
        var client = new OpenAiCompatClient(new HttpClient(), "t", new EndpointConfig("http://127.0.0.1:1", Wire: Wire.Responses));
        var ex = await Assert.ThrowsAsync<GattoConnectionException>(() => Collect(client));
        Assert.Equal("endpoint t unreachable — check network/base_url", ex.Message);
    }

    [Fact]
    public async Task Incomplete_is_length() =>
        Assert.Equal("length", (await Run(ResponsesStreams.Incomplete())).OfType<StreamEvent.Finished>().Single().FinishReason);

    [Fact]
    public async Task Incomplete_mid_call_hands_on_no_call()
    {
        var events = await Run(ResponsesStreams.IncompleteMidCall());
        Assert.DoesNotContain(events, e => e is StreamEvent.ToolCallReady);
        var f = events.OfType<StreamEvent.Finished>().Single();
        Assert.Equal("length", f.FinishReason);
        Assert.DoesNotContain(Items(f), i => i.GetProperty("type").GetString() == "function_call");
    }

    [Fact]
    public async Task A_call_closed_incomplete_is_not_handed_on()
    {
        var events = await Run(ResponsesStreams.IncompleteCallClosed());
        Assert.DoesNotContain(events, e => e is StreamEvent.ToolCallReady);
        var f = events.OfType<StreamEvent.Finished>().Single();
        Assert.Equal("length", f.FinishReason);
        Assert.Null(f.Items);
    }

    [Fact]
    public async Task An_empty_message_sets_nothing_apart() =>
        Assert.Equal("pong", Text(await Run(ResponsesStreams.EmptyMessageThenMessage())));

    [Fact]
    public async Task Failed_without_an_error_event_throws_its_sentence()
    {
        var nested = await Assert.ThrowsAsync<GattoHttpStatusException>(() =>
            Run(ResponsesStreams.FailedAlone("{\"message\":\"the provider is busy\",\"code\":\"server_is_overloaded\"}")));
        Assert.Equal("endpoint t: the provider is busy", nested.Message);
        var flat = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Run(ResponsesStreams.FailedAlone("\"quota spent\"")));
        Assert.Equal("endpoint t: quota spent", flat.Message);
    }

    [Fact]
    public async Task Cut_stream_is_truncated_without_calls_or_items()
    {
        var events = await Run(ResponsesStreams.Cut());
        Assert.IsType<StreamEvent.Truncated>(events[^1]);
        Assert.DoesNotContain(events, e => e is StreamEvent.ToolCallReady or StreamEvent.Finished);
    }

    [Fact]
    public async Task Unknown_event_is_skipped() =>
        Assert.Equal("pong", Text(await Run(ResponsesStreams.UnknownEvent())));

    [Fact]
    public async Task Usage_maps_input_and_output_tokens()
    {
        var usage = (await Run(ResponsesStreams.Pong())).OfType<StreamEvent.Finished>().Single().Usage!;
        Assert.Equal(new Usage(22, 5, 4), usage);
    }

    [Fact]
    public async Task Usage_raw_goes_to_OnUsage_unmapped()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.Pong());
        JsonElement? raw = null;
        var client = Client(s);
        client.OnUsage = u => raw = u;
        await Collect(client);
        Assert.Equal(22, raw!.Value.GetProperty("input_tokens").GetInt32());
        Assert.False(raw.Value.TryGetProperty("prompt_tokens", out _));
    }

    [Fact]
    public async Task Cache_key_is_sent_when_set()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.Pong());
        var client = Client(s);
        client.CacheKey = () => "session-key";
        await Collect(client);
        Assert.Equal("session-key", s.LastRequestBody!.Value.GetProperty("prompt_cache_key").GetString());
    }

    [Fact]
    public async Task Login_and_retry_run_on_this_wire()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(new FakeResponse(Status: 401, Body: "{\"error\":{\"message\":\"expired\"}}"));
        s.Enqueue(ResponsesStreams.Pong());
        var retries = 0;
        var endpoint = new EndpointConfig(s.BaseUrl, Wire: Wire.Responses,
            Headers: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Authorization"] = "Bearer t" + retries }),
            Retry: (_, _, _) => { retries++; return Task.FromResult(true); });

        var events = await Collect(Client(s, endpoint));

        Assert.Equal(1, retries);
        Assert.Equal("pong", Text(events));
        Assert.Equal(2, s.RequestCount);
        Assert.Equal(s.RequestBodies.First().GetRawText(), s.RequestBodies.Last().GetRawText());
    }

    [Fact]
    public async Task Count_and_tokenize_return_null_without_a_request()
    {
        await using var s = new FakeOpenAiServer();
        var client = Client(s);
        Assert.Null(await client.CountInputTokensAsync(Req(), default));
        Assert.Null(await client.TokenizeCountAsync("hi", default));
        Assert.Equal(0, s.RequestCount);
    }

    [Fact]
    public async Task Chat_body_never_writes_output_items()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(new FakeResponse(Frames: new[] { "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n", "data: [DONE]\n\n" }));
        var req = new ChatRequest("model-a", new[]
        {
            new ChatMessage("user", "hi"),
            new ChatMessage("assistant", "there", OutputItems: "[{\"type\":\"reasoning\",\"encrypted_content\":\"secret-cipher\"}]"),
            new ChatMessage("user", "again"),
        });
        await Collect(Client(s, new EndpointConfig(s.BaseUrl)), req);
        Assert.DoesNotContain("secret-cipher", s.LastRequestRaw);
        Assert.DoesNotContain("output_items", s.LastRequestRaw);
    }
}
