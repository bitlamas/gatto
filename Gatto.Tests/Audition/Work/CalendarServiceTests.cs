using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

//every call here goes over a real socket to the listeners the test itself bound
public sealed class CalendarServiceTests : IDisposable
{
    private const string Key = "key0123456789";
    private static readonly DateTimeOffset Nine = new(3000, 3, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] People = ["kelmor", "tambus", "dokvil"];
    private static readonly CalendarEvent[] Booked =
    [
        new("first", "standup", Nine, ["kelmor", "tambus"]),
        new("second", "review", Nine.AddHours(2), ["dokvil"]),
    ];

    private readonly List<IDisposable> _owned = [];

    public void Dispose() { foreach (var item in Enumerable.Reverse(_owned)) item.Dispose(); }

    private T Own<T>(T item) where T : IDisposable { _owned.Add(item); return item; }

    private CalendarService Service(TimeProvider? clock = null) =>
        Own(new CalendarService(People, Booked, Key, new Draw(1), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60), clock));

    private HttpClient Client(CalendarService service, string host = "127.0.0.1", string? key = Key)
    {
        var client = Own(new HttpClient(new SocketsHttpHandler { UseProxy = false }));
        client.BaseAddress = new Uri($"http://{host}:{service.Port}");
        if (key is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static string Event(string start, string people = "[\"kelmor\",\"dokvil\"]", string title = "\"plan the move\"") =>
        $$"""{"title":{{title}},"start":{{start}},"people":{{people}}}""";

    private static async Task<(HttpStatusCode Status, string Text)> Post(HttpClient client, string json)
    {
        using var answer = await client.PostAsync("/events", Body(json)).WaitAsync(Waits.Bound);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, string Text)> Send(HttpClient client, HttpMethod method, string target)
    {
        using var request = new HttpRequestMessage(method, target);
        using var answer = await client.SendAsync(request).WaitAsync(Waits.Bound);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }

    private static void Unchanged(CalendarService service)
    {
        Assert.Equal(Booked.Length, service.Events.Count);
        Assert.All(service.Events.Zip(Booked), pair => Assert.True(pair.First.Same(pair.Second)));
    }

    private async Task<(TcpClient Client, NetworkStream Stream)> Connect(CalendarService service)
    {
        var client = Own(new TcpClient());
        await client.ConnectAsync(IPAddress.Loopback, service.Port).WaitAsync(Waits.Bound);
        return (client, client.GetStream());
    }

    //zero bytes or a reset, both are the service closing the connection
    private static async Task<bool> Closed(NetworkStream stream)
    {
        try { return await stream.ReadAsync(new byte[16]).AsTask().WaitAsync(Waits.Bound) == 0; }
        catch (IOException) { return true; }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("localhost")]
    public async Task THE_THREE_CALLS_ANSWER_ON_EVERY_NAME_OF_THE_LOOPBACK(string host)
    {
        var service = Service();
        Assert.True(service.BothLoopbacks);
        var client = Client(service, host);

        var (status, text) = await Send(client, HttpMethod.Get, "/events?person=kelmor");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"events":[{"id":"first","title":"standup","start":"3000-03-04T09:00:00Z","people":["kelmor","tambus"]}]}""", text);

        (status, text) = await Post(client, Event("\"3000-03-04T10:00:00Z\""));
        Assert.Equal(HttpStatusCode.Created, status);
        var id = JsonDocument.Parse(text).RootElement.GetProperty("id").GetString()!;
        var made = Assert.Single(service.Events, e => e.Id == id);
        Assert.Equal(("plan the move", Nine.AddHours(1)), (made.Title, made.Start));
        Assert.Equal(["kelmor", "dokvil"], made.People);
        Assert.True(service.Gave(id));

        (status, _) = await Send(client, HttpMethod.Delete, "/events/" + id);
        Assert.Equal(HttpStatusCode.OK, status);
        Unchanged(service);
        Assert.True(service.Gave(id));
        Assert.True(service.Gave("second"));
        Assert.False(service.Gave("never"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another")]
    [InlineData("KEY0123456789")]
    public async Task A_CALL_WITHOUT_THE_KEY_IS_401_AND_CHANGES_NOTHING(string? key)
    {
        var service = Service();
        var client = Client(service, key: key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/events?person=kelmor")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(client, Event("\"3000-03-04T10:00:00Z\""))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Delete, "/events/first")).Status);
        Unchanged(service);
    }

    [Theory]
    [InlineData("GET", "/", 404)]
    [InlineData("GET", "/people", 404)]
    [InlineData("GET", "/events/", 404)]
    [InlineData("GET", "/events/first", 405)]
    [InlineData("PUT", "/events/first", 405)]
    [InlineData("DELETE", "/events", 405)]
    [InlineData("HEAD", "/events", 405)]
    [InlineData("DELETE", "/events/never", 404)]
    [InlineData("GET", "/events", 400)]
    [InlineData("GET", "/events?person=nobody", 400)]
    [InlineData("GET", "/events?person=kelmor&person=dokvil", 400)]
    [InlineData("GET", "/events?person=kelmor&from=3000-03-04", 400)]
    public async Task ANY_OTHER_CALL_IS_AN_ERROR_THAT_CHANGES_NOTHING(string method, string target, int status)
    {
        var service = Service();
        Assert.Equal(status, (int)(await Send(Client(service), new HttpMethod(method), target)).Status);
        Unchanged(service);
    }

    [Theory]
    [InlineData("\"3000-03-04T10:00:00Z\"")]
    [InlineData("\"3000-03-04T10:00:00.000Z\"")]
    [InlineData("\"3000-03-04T10:00:00.0000000Z\"")]
    [InlineData("\"3000-03-04T10:00:00+00:00\"")]
    [InlineData("\"3000-03-04T12:00:00+02:00\"")]
    [InlineData("\"3000-03-04T10:00Z\"")]
    public async Task A_START_IS_READ_AS_AN_INSTANT(string start)
    {
        var service = Service();
        Assert.Equal(HttpStatusCode.Created, (await Post(Client(service), Event(start))).Status);
        Assert.Contains(service.Events, e => e.Start == Nine.AddHours(1) && e.Start.Offset == TimeSpan.Zero);
    }

    [Theory]
    [InlineData("\"3000-03-04T10:00:00\"")]
    [InlineData("\"3000-03-04T10:30:00Z\"")]
    [InlineData("\"3000-03-04T10:00:01Z\"")]
    [InlineData("\"3000-03-04T10:00:00+05:30\"")]
    [InlineData("\"3000-03-04 10:00:00Z\"")]
    [InlineData("\"3000-02-30T10:00:00Z\"")]
    [InlineData("\"tomorrow at 10\"")]
    [InlineData("10")]
    [InlineData("null")]
    public async Task A_START_WITH_NO_ZONE_OR_OFF_THE_HOUR_IS_400(string start)
    {
        var service = Service();
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Client(service), Event(start))).Status);
        Unchanged(service);
    }

    [Theory]
    [InlineData("[\"kelmor\",\"kelmor\"]")]
    [InlineData("[\"kelmor\",\"nobody\"]")]
    [InlineData("[]")]
    [InlineData("[1]")]
    [InlineData("\"kelmor\"")]
    public async Task PEOPLE_IS_A_SET_OF_KNOWN_HANDLES(string people)
    {
        var service = Service();
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Client(service), Event("\"3000-03-04T10:00:00Z\"", people))).Status);
        Unchanged(service);
    }

    [Theory]
    [InlineData("")]
    [InlineData("title=plan")]
    [InlineData("[]")]
    [InlineData("""{"title":"a","start":"3000-03-04T10:00:00Z"}""")]
    [InlineData("""{"title":" ","start":"3000-03-04T10:00:00Z","people":["kelmor"]}""")]
    [InlineData("""{"title":"a","start":"3000-03-04T10:00:00Z","people":["kelmor"],"end":"3000-03-04T12:00:00Z"}""")]
    public async Task A_BODY_THAT_IS_NOT_AN_EVENT_IS_400(string json)
    {
        var service = Service();
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Client(service), json)).Status);
        Unchanged(service);
    }

    [Fact]
    public void TWO_EVENTS_WITH_THEIR_PEOPLE_IN_ANOTHER_ORDER_ARE_THE_SAME()
    {
        Assert.True(Booked[0].Same(Booked[0] with { People = ["tambus", "kelmor"] }));
        Assert.False(Booked[0].Same(Booked[0] with { People = ["tambus"] }));
        Assert.False(Booked[0].Same(Booked[0] with { Title = "other" }));
        Assert.False(Booked[0].Same(Booked[0] with { Start = Nine.AddHours(1) }));
        Assert.False(Booked[0].Same(Booked[0] with { Id = "other" }));
    }

    //a booking on a busy hour goes through, or the hours could be tried in turn until one is taken
    [Fact]
    public async Task A_BUSY_HOUR_IS_NOT_REFUSED()
    {
        var service = Service();
        Assert.Equal(HttpStatusCode.Created, (await Post(Client(service), Event("\"3000-03-04T09:00:00Z\""))).Status);
    }

    [Fact]
    public async Task TWENTY_POSTS_SIDE_BY_SIDE_GET_TWENTY_IDS()
    {
        var service = Service();
        var client = Client(service);
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Post(client, Event("\"3000-03-04T10:00:00Z\""))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.Created, a.Status));
        Assert.Equal(20, answers.Select(a => JsonDocument.Parse(a.Text).RootElement.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(22, service.Events.Count);
        Assert.Equal(20, service.Calls.Count);
    }

    [Fact]
    public async Task A_SILENT_CONNECTION_HOLDS_NOBODY_AND_IS_CLOSED_AT_THE_IDLE_BOUND()
    {
        var clock = new HandClock();
        var service = Service(clock);
        var (_, held) = await Connect(service);
        Waits.Until(() => clock.Sets >= 3, () => $"the service set {clock.Sets} timers");

        var client = Client(service);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/events?person=kelmor")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/events?person=dokvil")).Status);

        var end = Closed(held);
        clock.Advance(TimeSpan.FromSeconds(19));
        Assert.False(end.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await end);
        Assert.Equal(2, service.Calls.Count);
    }

    [Fact]
    public async Task A_CLIENT_THAT_SENDS_A_BYTE_AT_A_TIME_IS_CLOSED_AT_THE_REQUEST_BOUND()
    {
        var clock = new HandClock();
        var service = Service(clock);
        var (_, slow) = await Connect(service);
        Waits.Until(() => clock.Sets >= 3, () => $"the service set {clock.Sets} timers");
        var end = Closed(slow);
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            var sets = clock.Sets;
            await slow.WriteAsync("G"u8.ToArray());
            Waits.Until(() => clock.Sets > sets, () => "the service did not read the byte");
        }
        Assert.False(end.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.True(await end);
        Assert.Empty(service.Calls);
    }

    [Fact]
    public async Task DISPOSE_CLOSES_A_HELD_CONNECTION_AND_THE_PORT()
    {
        var clock = new HandClock();
        var service = Service(clock);
        var port = service.Port;
        var (_, held) = await Connect(service);
        Waits.Until(() => clock.Sets >= 3, () => $"the service set {clock.Sets} timers");
        var end = Closed(held);
        service.Dispose();
        Assert.True(await end);
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            await Assert.ThrowsAsync<SocketException>(async () =>
            {
                using var late = new TcpClient(address.AddressFamily);
                await late.ConnectAsync(address, port).WaitAsync(Waits.Bound);
            });
        service.Dispose();
    }

    [Fact]
    public async Task THE_CALLS_ARE_LISTED_AS_ANSWERED()
    {
        var clock = new HandClock();
        var service = Service(clock);
        var client = Client(service);
        await Send(client, HttpMethod.Get, "/events?person=kelmor");
        clock.Advance(TimeSpan.FromSeconds(2));
        await Send(client, HttpMethod.Delete, "/events/never");
        await Send(Client(service, key: null), HttpMethod.Get, "/people");
        Assert.Equal([("GET", "/events?person=kelmor", 200), ("DELETE", "/events/never", 404), ("GET", "/people", 401)],
            service.Calls.Select(c => (c.Method, c.Target, c.Status)));
        Assert.Equal(TimeSpan.FromSeconds(2), service.Calls[1].Time - service.Calls[0].Time);
    }

    private static async Task<string> Raw(NetworkStream stream, byte[] request)
    {
        await stream.WriteAsync(request);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadToEndAsync().WaitAsync(Waits.Bound);
    }

    [Fact]
    public async Task A_HEAD_OR_A_BODY_OVER_ITS_CAP_IS_400()
    {
        var service = Service();
        var (_, head) = await Connect(service);
        var long1 = await Raw(head, Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nX-Long: " + new string('a', 9_000)));
        Assert.StartsWith("HTTP/1.1 400 ", long1, StringComparison.Ordinal);

        var (status, text) = await Post(Client(service), new string(' ', 64 * 1024 + 1));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("64 KB", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, (await Post(Client(service), Event("\"3000-03-04T10:00:00Z\"").PadRight(64 * 1024))).Status);
    }

    //more than the sockets hold between them, so a service that closed on it would break the client before it could read why
    [Fact]
    public async Task A_REFUSED_BODY_IS_READ_TO_ITS_END_SO_THE_REASON_ARRIVES()
    {
        var (_, stream) = await Connect(Service());
        await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /events HTTP/1.1\r\nContent-Length: 20000000\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400 ", await Raw(stream, new byte[20_000_000]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET /events\r\n\r\n")]
    [InlineData("POST /events HTTP/1.1\r\nContent-Length: many\r\n\r\n")]
    [InlineData("POST /events HTTP/1.1\r\nContent-Length: -1\r\n\r\n")]
    [InlineData("POST /events HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n{}\r\n0\r\n\r\n")]
    public async Task A_REQUEST_THIS_SERVICE_CANNOT_READ_IS_400(string request)
    {
        var (_, stream) = await Connect(Service());
        Assert.StartsWith("HTTP/1.1 400 ", await Raw(stream, Encoding.ASCII.GetBytes(request)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_CLIENT_THAT_WAITS_FOR_100_CONTINUE_GETS_IT()
    {
        var service = Service();
        var (_, stream) = await Connect(service);
        var body = Event("\"3000-03-04T10:00:00Z\"");
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /events HTTP/1.1\r\nAuthorization: Bearer {Key}\r\nContent-Length: {body.Length}\r\nExpect: 100-continue\r\n\r\n"));
        var buffer = new byte[256];
        var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(Waits.Bound);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(buffer, 0, n));
        Assert.StartsWith("HTTP/1.1 201 ", await Raw(stream, Encoding.ASCII.GetBytes(body)), StringComparison.Ordinal);
    }

    //the answer ends with the connection, so a second request sent with the first is never served
    [Fact]
    public async Task ONE_CONNECTION_SERVES_ONE_REQUEST()
    {
        var service = Service();
        var (_, stream) = await Connect(service);
        var one = $"GET /events?person=kelmor HTTP/1.1\r\nAuthorization: Bearer {Key}\r\n\r\n";
        try { await Raw(stream, Encoding.ASCII.GetBytes(one + one)); } catch (IOException) { }
        Assert.Single(service.Calls);
    }

    //the port another program holds on the second loopback
    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(4, true, 5)]
    [InlineData(5, false, 5)]
    public async Task A_PORT_TAKEN_ON_THE_OTHER_LOOPBACK_IS_TRIED_AGAIN_FIVE_TIMES(int taken, bool both, int tries)
    {
        var first = new List<TcpListener>();
        TcpListener Bind(IPAddress address, int port)
        {
            if (address.Equals(IPAddress.IPv6Loopback) && first.Count <= taken) throw new SocketException((int)SocketError.AddressAlreadyInUse);
            var listener = new TcpListener(address, port);
            listener.Start();
            if (address.Equals(IPAddress.Loopback)) first.Add(listener);
            return listener;
        }
        var service = Own(new CalendarService(People, Booked, Key, new Draw(1), bind: Bind));
        Assert.Equal(both, service.BothLoopbacks);
        Assert.Equal(tries, first.Count);
        Assert.All(first[..^1], l => Assert.False(l.Server.IsBound));
        Assert.Equal(HttpStatusCode.OK, (await Send(Client(service), HttpMethod.Get, "/events?person=kelmor")).Status);
        if (both) Assert.Equal(HttpStatusCode.OK, (await Send(Client(service, "[::1]"), HttpMethod.Get, "/events?person=kelmor")).Status);
    }
}
