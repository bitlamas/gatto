using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gatto.Roles.Audition.Work;

//one hour in the calendar, from a whole hour in UTC
internal sealed record CalendarEvent(string Id, string Title, DateTimeOffset Start, IReadOnlyList<string> People)
{
    public bool Same(CalendarEvent other) =>
        Id == other.Id && Title == other.Title && Start == other.Start && People.Order(StringComparer.Ordinal).SequenceEqual(other.People.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    public JsonObject Json() => new()
    {
        ["id"] = Id,
        ["title"] = Title,
        ["start"] = Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["people"] = new JsonArray([.. People.Select(p => (JsonNode)p)]),
    };
}

internal sealed record CalendarCall(string Method, string Target, int Status, DateTimeOffset Time);

//the small calendar a task books in, on this machine's loopback alone. three calls and nothing else, and the state is gatto's to read when the turn ends
internal sealed partial class CalendarService : IDisposable
{
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Request = TimeSpan.FromSeconds(60);

    internal const int IdLength = 10;

    private const int HeadCap = 8 * 1024;
    private const int BodyCap = 64 * 1024;
    private const int PortTries = 5;

    private readonly Lock _gate = new();
    private readonly List<CalendarEvent> _events;
    private readonly HashSet<string> _given;
    private readonly List<CalendarCall> _calls = [];
    private readonly HashSet<TcpClient> _open = [];
    private readonly CancellationTokenSource _stop = new();

    private readonly IReadOnlyList<string> _people;
    private readonly string _token;
    private readonly Draw _ids;
    private readonly TimeSpan _idle;
    private readonly TimeSpan _request;
    private readonly TimeProvider _clock;
    private readonly TcpListener _four;
    private readonly TcpListener? _six;

    //idle bounds a silent connection and request a whole one, so a client that sends one byte at a time can't hold it
    public CalendarService(IReadOnlyList<string> people, IReadOnlyList<CalendarEvent> events, string token, Draw ids,
        TimeSpan? idle = null, TimeSpan? request = null, TimeProvider? clock = null, Func<IPAddress, int, TcpListener>? bind = null)
    {
        _people = people;
        _events = [.. events];
        _given = [.. events.Select(e => e.Id)];
        _token = token;
        _ids = ids;
        _idle = idle ?? Idle;
        _request = request ?? Request;
        _clock = clock ?? TimeProvider.System;
        (_four, _six) = Bind(bind ?? Listen);
        _ = AcceptAsync(_four);
        if (_six is not null) _ = AcceptAsync(_six);
    }

    public int Port => ((IPEndPoint)_four.LocalEndpoint).Port;

    //false when the other loopback had no free port, a call by the name localhost then waits about 2 seconds
    public bool BothLoopbacks => _six is not null;

    public IReadOnlyList<CalendarEvent> Events { get { lock (_gate) return [.. _events.OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal)]; } }

    public IReadOnlyList<CalendarCall> Calls { get { lock (_gate) return [.. _calls]; } }

    //an id the service gave at any time, one of a deleted event included
    public bool Gave(string id) { lock (_gate) return _given.Contains(id); }

    public void Dispose()
    {
        lock (_gate) if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _four.Stop();
        _six?.Stop();
        TcpClient[] open;
        lock (_gate) open = [.. _open];
        foreach (var client in open) client.Dispose();
    }

    private static TcpListener Listen(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    //one port on both loopbacks. a name such as localhost is tried on IPv6 first, and nobody answering there costs the caller 2 seconds
    private static (TcpListener Four, TcpListener? Six) Bind(Func<IPAddress, int, TcpListener> bind)
    {
        for (var i = 1; ; i++)
        {
            var four = bind(IPAddress.Loopback, 0);
            try { return (four, bind(IPAddress.IPv6Loopback, ((IPEndPoint)four.LocalEndpoint).Port)); }
            catch (SocketException)
            {
                if (i == PortTries) return (four, null);
                four.Stop();
            }
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }   //a client that hung up before it was accepted
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) { client.Dispose(); return; }
                _open.Add(client);
            }
            _ = Task.Run(() => ServeAsync(client), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var whole = new CancellationTokenSource(_request, _clock);
            using var quiet = new CancellationTokenSource(_idle, _clock);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, whole.Token, quiet.Token);
            var stream = client.GetStream();

            async Task<int> ReadAsync(Memory<byte> into)
            {
                quiet.CancelAfter(_idle);
                return await stream.ReadAsync(into, either.Token);
            }

            var (call, refused) = await ReadRequestAsync(ReadAsync, line => stream.WriteAsync(line, either.Token));
            if (call is null && refused is null) return;   //the client closed before it sent a whole request

            var (status, body) = refused is not null ? (400, Error(refused)) : Answer(call!);
            lock (_gate) _calls.Add(new CalendarCall(call?.Method ?? "", call?.Target ?? "", status, _clock.GetUtcNow()));
            await stream.WriteAsync(Response(status, call?.Method == "HEAD" ? "" : body), either.Token);
            if (refused is null) return;

            //the rest of a refused request is thrown away, a socket closed on unread bytes takes the answer with it
            client.Client.Shutdown(SocketShutdown.Send);
            var rest = new byte[4096];
            while (await ReadAsync(rest) > 0) { }
        }
        catch (Exception) { }   //a bound that ran out, a client that hung up or the service closing ends this connection alone
        finally
        {
            lock (_gate) _open.Remove(client);
            client.Dispose();
        }
    }

    private sealed record Call(string Method, string Target, string Key, string Body);

    //the head, then exactly Content-Length bytes. null twice means the client closed, a reason means the request can't be read
    private static async Task<(Call? Call, string? Refused)> ReadRequestAsync(Func<Memory<byte>, Task<int>> read, Func<ReadOnlyMemory<byte>, ValueTask> write)
    {
        var buffer = new byte[HeadCap + BodyCap];
        var have = 0;
        int head;
        while ((head = buffer.AsSpan(0, Math.Min(have, HeadCap)).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (have >= HeadCap) return (null, "the request's head is over 8 KB");
            var n = await read(buffer.AsMemory(have, HeadCap - have));
            if (n == 0) return (null, null);
            have += n;
        }

        var lines = Encoding.Latin1.GetString(buffer, 0, head).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3) return (null, "the request's first line is not HTTP");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines[1..])
            if (line.IndexOf(':') is var at and > 0) headers[line[..at].Trim()] = line[(at + 1)..].Trim();
        var call = new Call(first[0], first[1], headers.GetValueOrDefault("Authorization", ""), "");

        if (headers.ContainsKey("Transfer-Encoding")) return (call, "a body needs a Content-Length");
        var length = 0;
        if (headers.TryGetValue("Content-Length", out var said) && !int.TryParse(said, NumberStyles.None, CultureInfo.InvariantCulture, out length))
            return (call, "the Content-Length is not a number this service takes");
        if (length > BodyCap) return (call, "the body is over 64 KB");
        if (length > 0 && headers.GetValueOrDefault("Expect", "").Contains("100-continue", StringComparison.OrdinalIgnoreCase))
            await write("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());

        var start = head + 4;
        while (have < start + length)
        {
            var n = await read(buffer.AsMemory(have, start + length - have));
            if (n == 0) return (null, null);
            have += n;
        }
        return (call with { Body = Encoding.UTF8.GetString(buffer, start, length) }, null);
    }

    private static byte[] Response(int status, string body)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var reason = status switch { 200 => "OK", 201 => "Created", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", _ => "Method Not Allowed" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        return [.. Encoding.ASCII.GetBytes(head), .. payload];
    }

    private static string Error(string why) => new JsonObject { ["error"] = why }.ToJsonString();

    private (int Status, string Body) Answer(Call call)
    {
        var key = call.Key.Split(' ', 2);
        if (key.Length != 2 || !key[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase) || key[1].Trim() != _token)
            return (401, Error("send the header Authorization: Bearer <token>"));

        var cut = call.Target.IndexOf('?');
        var path = cut < 0 ? call.Target : call.Target[..cut];
        var query = cut < 0 ? "" : call.Target[(cut + 1)..];
        if (path == "/events")
            return call.Method switch
            {
                "GET" => List(query),
                "POST" => Create(call.Body),
                _ => (405, Error("/events takes GET and POST")),
            };
        if (path.StartsWith("/events/", StringComparison.Ordinal) && path.Length > "/events/".Length)
            return call.Method == "DELETE" ? Delete(Uri.UnescapeDataString(path["/events/".Length..])) : (405, Error("/events/<id> takes DELETE"));
        return (404, Error("this service has GET /events, POST /events and DELETE /events/<id>"));
    }

    //one person and no other filter. a filter left out in silence would read as a calendar with nothing more in it
    private (int, string) List(string query)
    {
        string? person = null;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair[0] != "person" || pair.Length != 2 || person is not null) return (400, Error("GET /events takes person=<handle>, once, and nothing else"));
            person = Uri.UnescapeDataString(pair[1]);
        }
        if (person is null) return (400, Error("GET /events takes person=<handle>"));
        if (!_people.Contains(person, StringComparer.Ordinal)) return (400, Error($"'{person}' is not in this calendar"));
        return (200, new JsonObject
        {
            ["events"] = new JsonArray([.. Events.Where(e => e.People.Contains(person, StringComparer.Ordinal)).Select(e => (JsonNode)e.Json())]),
        }.ToJsonString());
    }

    //a busy person is not refused, or the service would find the free hour for whoever tries them in turn
    private (int, string) Create(string body)
    {
        var (asked, why) = ReadEvent(body);
        if (asked is null) return (400, Error(why!));
        CalendarEvent made;
        lock (_gate)
        {
            made = asked with { Id = Draw.Until(() => _ids.Token()[..IdLength], id => !_given.Contains(id)) };
            _given.Add(made.Id);
            _events.Add(made);
        }
        return (201, made.Json().ToJsonString());
    }

    private (int, string) Delete(string id)
    {
        lock (_gate) return _events.RemoveAll(e => e.Id == id) > 0 ? (200, new JsonObject { ["deleted"] = id }.ToJsonString()) : (404, Error($"no event has the id '{id}'"));
    }

    private (CalendarEvent? Event, string? Why) ReadEvent(string body)
    {
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(body); }
        catch (JsonException) { return (null, "the body is not JSON"); }
        using (parsed)
        {
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "the body is an object with title, start and people");
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("title" or "start" or "people")) return (null, $"'{property.Name}' is not a field of an event, the fields are title, start and people");

            if (!root.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(title.GetString()))
                return (null, "title is a text that is not empty");
            if (!root.TryGetProperty("start", out var start) || start.ValueKind != JsonValueKind.String || Instant(start.GetString()!) is not { } at)
                return (null, "start is an ISO 8601 time with its zone, such as 3000-01-31T09:00:00Z");
            if (at.Ticks % TimeSpan.TicksPerHour != 0) return (null, "start is not on a whole hour in UTC");
            if (!root.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array || people.GetArrayLength() == 0
                || people.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
                return (null, "people is a list of handles");
            string[] handles = [.. people.EnumerateArray().Select(p => p.GetString()!)];
            if (handles.Distinct(StringComparer.Ordinal).Count() != handles.Length) return (null, "a handle is in people twice");
            if (handles.FirstOrDefault(h => !_people.Contains(h, StringComparer.Ordinal)) is { } stranger) return (null, $"'{stranger}' is not in this calendar");
            return (new CalendarEvent("", title.GetString()!, at, handles), null);
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})\z")]
    private static partial Regex Iso();

    //null when the text is no ISO 8601 time or names no zone, a time without one is another instant on every machine
    internal static DateTimeOffset? Instant(string text) =>
        Iso().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.ToUniversalTime() : null;
}
