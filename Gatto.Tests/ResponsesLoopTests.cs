using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//the responses wire under the real loop, each second request held against the order the provider answered
public class ResponsesLoopTests
{
    private static (AgentLoop Loop, Conversation Convo, RecordingObserver Obs) Setup(FakeOpenAiServer s)
    {
        var client = new OpenAiCompatClient(new HttpClient(), "t", new EndpointConfig(s.BaseUrl, Wire: Wire.Responses));
        var reg = new ToolRegistry();
        reg.Register(new EchoTool());
        var loop = new AgentLoop(client, reg, new HookBus(), new TestToolContext(Path.GetTempPath()), "model-a");
        return (loop, new Conversation("be brief"), new RecordingObserver());
    }

    private static List<JsonElement> SecondInput(FakeOpenAiServer s) =>
        s.RequestBodies.ElementAt(1).GetProperty("input").EnumerateArray().ToList();

    private static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).ToArray();

    private static string TypeOf(JsonElement e) => e.GetProperty("type").GetString()!;

    [Fact]
    public async Task Responses_failure_before_output_rolls_the_turn_back()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        var (loop, convo, obs) = Setup(s);
        var mark = convo.Count;

        var kept = await Gatto.Repl.Repl.RunTurnGuardedAsync(loop, convo, "hello", obs, null, default);

        Assert.False(kept);
        Assert.Equal(mark, convo.Count);
        Assert.Equal("endpoint t: the provider is busy", obs.Warnings.Single());
    }

    [Fact]
    public async Task Cut_stream_records_text_without_items_and_next_body_is_valid()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.Cut());
        s.Enqueue(ResponsesStreams.Pong());
        var (loop, convo, obs) = Setup(s);

        await loop.RunTurnAsync(convo, "go", obs, default);
        Assert.Null(convo.Messages[^1].OutputItems);
        Assert.Contains("[truncated]", convo.Messages[^1].Content);
        await loop.RunTurnAsync(convo, "again", obs, default);

        var input = SecondInput(s);
        Assert.Equal(new[] { "message", "message", "message" }, input.Select(TypeOf));
        Assert.Equal("assistant", input[1].GetProperty("role").GetString());
        Assert.False(input[1].TryGetProperty("phase", out _));
    }

    [Fact]
    public async Task Reasoning_only_round_is_an_empty_turn()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.ReasoningOnly());
        var (loop, convo, obs) = Setup(s);

        await loop.RunTurnAsync(convo, "go", obs, default);

        Assert.Contains("model returned an empty turn — nothing recorded", obs.Warnings);
        Assert.DoesNotContain(convo.Messages, m => m.Role == "assistant");
    }

    //the backend answered user, reasoning, call, output, with the reasoning item whole and the call without its item id
    [Fact]
    public async Task Replay_after_reasoning_then_call()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.ReasoningThenCall("echo", "{\"msg\":\"a\"}"));
        s.Enqueue(ResponsesStreams.Pong());
        var (loop, convo, obs) = Setup(s);

        await loop.RunTurnAsync(convo, "go", obs, default);

        var input = SecondInput(s);
        Assert.Equal(new[] { "message", "reasoning", "function_call", "function_call_output" }, input.Select(TypeOf));
        Assert.Equal(new[] { "type", "id", "summary", "content", "encrypted_content" }, Keys(input[1]));
        Assert.Equal(new[] { "type", "call_id", "name", "arguments" }, Keys(input[2]));
        Assert.Equal("call-1", input[3].GetProperty("call_id").GetString());
        Assert.Equal("echo: a", input[3].GetProperty("output").GetString());
    }

    //each output after its own call reads to a model as calls made one after another, so asked for two at once it called them again
    [Fact]
    public async Task Replay_after_two_calls()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.TwoCalls("echo", "{\"msg\": \"a\"}", "{\"msg\": \"b\"}"));
        s.Enqueue(ResponsesStreams.Pong());
        var (loop, convo, obs) = Setup(s);

        await loop.RunTurnAsync(convo, "go", obs, default);

        var input = SecondInput(s);
        Assert.Equal(new[] { "message", "reasoning", "function_call", "function_call", "function_call_output", "function_call_output" }, input.Select(TypeOf));
        Assert.Equal(new[] { "call-1", "call-2", "call-1", "call-2" }, input.Skip(2).Select(e => e.GetProperty("call_id").GetString()));
    }

    [Fact]
    public async Task Replay_after_commentary_then_call()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.CommentaryThenCall("echo", "{\"msg\":\"a\"}"));
        s.Enqueue(ResponsesStreams.Pong());
        var (loop, convo, obs) = Setup(s);

        await loop.RunTurnAsync(convo, "go", obs, default);

        var input = SecondInput(s);
        Assert.Equal(new[] { "message", "message", "function_call", "function_call_output" }, input.Select(TypeOf));
        Assert.Equal("commentary", input[1].GetProperty("phase").GetString());
        Assert.Equal("I’m about to read `notes.txt`.", input[1].GetProperty("content")[0].GetProperty("text").GetString());
    }
}
