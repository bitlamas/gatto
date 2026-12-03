using Gatto.Core.Client;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//a reply the server failed is asked for again on the endpoint's word, the same bytes each time, and never once the model wrote something
[Collection("e2e")]
public class ResendTests
{
    private sealed class Asked
    {
        public readonly List<(int Status, string Body, int Tried)> Calls = new();
    }

    //an endpoint that resends whatever it is asked about, up to a count
    private static (OpenAiCompatClient Client, Asked Asked) Build(FakeOpenAiServer s, int of = 3, TimeSpan? wait = null, Wire wire = Wire.Responses)
    {
        var asked = new Asked();
        var endpoint = new EndpointConfig(s.BaseUrl, Wire: wire, Resend: (status, body, tried) =>
        {
            asked.Calls.Add((status, body, tried));
            return tried < of ? new Resend(wait ?? TimeSpan.Zero, of) : null;
        });
        return (new OpenAiCompatClient(new HttpClient(), "t", endpoint), asked);
    }

    private static ChatRequest Req(int tried = 0) =>
        new("model-a", new[] { new ChatMessage("system", "be brief"), new ChatMessage("user", "hi") }, Tried: tried);

    private static async Task<List<StreamEvent>> Collect(IChatClient c, ChatRequest? req = null, CancellationToken ct = default)
    {
        var events = new List<StreamEvent>();
        await foreach (var e in c.StreamAsync(req ?? Req(), ct)) events.Add(e);
        return events;
    }

    private static string Text(IEnumerable<StreamEvent> events) => string.Concat(events.OfType<StreamEvent.TextDelta>().Select(t => t.Text));

    [Fact]
    public async Task A_failure_before_output_is_resent_with_the_same_bytes()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        s.Enqueue(ResponsesStreams.Pong());
        var (client, asked) = Build(s);

        var events = await Collect(client);

        Assert.Equal("pong", Text(events));
        Assert.Equal(3, s.RequestCount);
        Assert.Single(s.RequestBodies.Select(b => b.GetRawText()).Distinct());
        Assert.Equal([0, 1], asked.Calls.Select(c => c.Tried));
        Assert.All(asked.Calls, c => Assert.Contains("server_is_overloaded", c.Body));
        var waits = events.OfType<StreamEvent.Waiting>().ToList();
        Assert.Equal([(1, 3), (2, 3)], waits.Select(w => (w.Tried, w.Of)));
        Assert.Equal("endpoint t: the provider is busy", waits[0].Said);
    }

    [Fact]
    public async Task The_last_failure_is_the_providers_sentence()
    {
        await using var s = new FakeOpenAiServer();
        for (var i = 0; i < 3; i++) s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        var (client, _) = Build(s, of: 2);

        var ex = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Collect(client));

        Assert.Equal("endpoint t: the provider is busy", ex.Message);
        Assert.Equal(3, s.RequestCount);
    }

    [Fact]
    public async Task A_refused_status_asks_the_endpoint_with_its_own_status()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(new FakeResponse(Status: 503, Body: "{\"error\":{\"message\":\"busy\"}}"));
        s.Enqueue(ResponsesStreams.Pong());
        var (client, asked) = Build(s);

        Assert.Equal("pong", Text(await Collect(client)));
        Assert.Equal(503, asked.Calls.Single().Status);
    }

    [Fact]
    public async Task A_stream_that_stops_before_output_is_resent()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(new FakeResponse(Frames: ["data: {\"type\":\"response.created\",\"response\":{\"model\":\"model-a\"}}\n\n"]));
        s.Enqueue(ResponsesStreams.Pong());
        var (client, asked) = Build(s);

        Assert.Equal("pong", Text(await Collect(client)));
        Assert.Equal((200, ""), (asked.Calls.Single().Status, asked.Calls.Single().Body));
    }

    [Fact]
    public async Task A_failure_after_output_is_handed_on_with_the_wait_and_sent_once()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedAfterOutput());
        var (client, _) = Build(s, wait: TimeSpan.FromSeconds(7));

        var events = await Collect(client, Req(tried: 1));

        Assert.Equal("par", Text(events));
        var cut = Assert.IsType<StreamEvent.Truncated>(events[^1]);
        Assert.Equal("endpoint t: the provider is busy", cut.Said);
        Assert.Equal((TimeSpan.FromSeconds(7), 3), (cut.Again!.Wait, cut.Again.Of));
        Assert.Equal(1, cut.Tried);
        Assert.Equal(1, s.RequestCount);
    }

    [Fact]
    public async Task An_endpoint_with_no_resend_fails_as_it_did()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        s.Enqueue(ResponsesStreams.FailedAfterOutput());
        var client = new OpenAiCompatClient(new HttpClient(), "t", new EndpointConfig(s.BaseUrl, Wire: Wire.Responses));

        await Assert.ThrowsAsync<GattoHttpStatusException>(() => Collect(client));
        var cut = Assert.IsType<StreamEvent.Truncated>((await Collect(client))[^1]);
        Assert.Null(cut.Again);
    }

    [Fact]
    public async Task A_cancel_during_the_wait_ends_it_with_no_second_request()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        var (client, _) = Build(s, wait: TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource();
        var seen = new List<StreamEvent>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var e in client.StreamAsync(Req(), cts.Token))
            {
                seen.Add(e);
                if (e is StreamEvent.Waiting) cts.Cancel();
            }
        });

        Assert.Single(seen.OfType<StreamEvent.Waiting>());
        Assert.Equal(1, s.RequestCount);
    }

    [Fact]
    public async Task A_resend_that_throws_gives_up_with_the_providers_sentence()
    {
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedBeforeOutput());
        var client = new OpenAiCompatClient(new HttpClient(), "t",
            new EndpointConfig(s.BaseUrl, Wire: Wire.Responses, Resend: (_, _, _) => throw new InvalidOperationException("script")));

        var ex = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Collect(client));
        Assert.Equal("endpoint t: the provider is busy", ex.Message);
    }

    [Fact]
    public async Task A_long_provider_sentence_keeps_its_request_id()
    {
        var sentence = "An error occurred while processing your request. " + new string('x', 180) + " request ID 00000000-1111-2222-3333-444444444444 in your message.";
        await using var s = new FakeOpenAiServer();
        s.Enqueue(ResponsesStreams.FailedWith("{\"message\":\"" + sentence + "\",\"code\":\"server_error\"}"));
        var client = new OpenAiCompatClient(new HttpClient(), "t", new EndpointConfig(s.BaseUrl, Wire: Wire.Responses));

        var ex = await Assert.ThrowsAsync<GattoHttpStatusException>(() => Collect(client));
        Assert.EndsWith("444444444444 in your message.", ex.Message);
    }
}
