using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Gatto.Core.Client;

public sealed class OpenAiCompatClient : IChatClient, Gatto.Core.Client.ITokenCounter
{
    private readonly HttpClient http;
    private readonly string launchName;
    private readonly EndpointConfig launchEndpoint;
    private readonly string baseUrl;
    private readonly IWireLog? wireLog;
    private readonly string? downHint;
    private readonly IWire wire;
    private readonly Trace trace;

    //the deadline of each /props and counting probe, 2 s unless a test gives its fake server the room the suite's load takes
    internal TimeSpan ProbeDeadline { get; init; } = TimeSpan.FromSeconds(2);

    //demands a resolved BaseUrl, and downHint replaces the advice for an endpoint gatto built itself (the status branches keep the server's own words)
    public OpenAiCompatClient(HttpClient http, string endpointName, EndpointConfig endpoint,
        IWireLog? wireLog = null, string? downHint = null, bool returnProgress = false, Trace? trace = null)
    {
        this.trace = trace ?? Trace.Off;
        if (endpoint.BaseUrl is null)
            throw new GattoConfigException($"endpoint '{endpointName}' has no base_url resolved");
        this.http = http;
        launchName = endpointName;
        launchEndpoint = endpoint;
        this.wireLog = wireLog;
        this.downHint = downHint;
        baseUrl = endpoint.BaseUrl;
        wire = endpoint.Wire == Wire.Responses ? new ResponsesWire() : new ChatWire(returnProgress);
    }

    //the endpoint in force, asked at each use, since a role can move the session behind the same address
    public Func<(string Name, EndpointConfig Config)>? Current { get; set; }

    private string NowName => Current is { } current ? current().Name : launchName;

    private EndpointConfig Now => Current is { } current ? current().Config : launchEndpoint;

    //the one sentence for nothing answering, so the two catch blocks can't drift apart on it
    private string DownMessage(string model) =>
        downHint
        ?? (NowName == "local"
            //say which terminal to run it in, this line is read inside a running gatto. the word is "another" rather than "new" for -p, which already runs in a terminal
            ? $"server down, in another terminal, run: gatto serve start {model}"
            : $"endpoint {NowName} unreachable, check network/base_url");

    public IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request, CancellationToken ct = default) =>
        StreamAsync(request, 0, ct);

    //sends again what the server failed, on the endpoint's word and only while the model has written nothing
    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatRequest request, long traceParent, [EnumeratorCancellation] CancellationToken ct)
    {
        var tried = request.Tried;
        while (true)
        {
            Resend? again = null;
            var said = "";
            var wrote = false;
            await using (var once = OnceAsync(request, traceParent, ct).GetAsyncEnumerator(ct))
                while (again is null)
                {
                    StreamEvent? ev = null;
                    try { if (await once.MoveNextAsync()) ev = once.Current; }
                    catch (GattoHttpStatusException ex) when (!wrote && ex is not GattoContextOverflowException
                        && (again = ResendAfter(ex.StatusCode, ex.Body, tried)) is not null)
                    {
                        said = ex.Message;
                        break;
                    }
                    if (ev is null) yield break;
                    if (ev is StreamEvent.Truncated cut)
                    {
                        var word = ResendAfter(200, cut.Body, tried);
                        if (word is not null && !wrote)
                        {
                            again = word;
                            said = cut.Said ?? $"endpoint {NowName}: the stream stopped before the reply";
                            break;
                        }
                        ev = cut with { Again = word, Tried = tried };
                    }
                    if (IsDelta(ev)) wrote = true;
                    yield return ev;
                }
            tried++;
            yield return new StreamEvent.Waiting(tried, again!.Of, again.Wait, said);
            await Task.Delay(again.Wait, ct);
        }
    }

    //a script that throws gives up, so the provider's own sentence is what the user reads
    private Resend? ResendAfter(int status, string body, int tried)
    {
        try { return Now.Resend?.Invoke(status, body, tried) is { } r && tried < r.Of && r.Wait >= TimeSpan.Zero ? r : null; }
        catch (Exception) { return null; }
    }

    private async IAsyncEnumerable<StreamEvent> OnceAsync(
        ChatRequest request, long traceParent, [EnumeratorCancellation] CancellationToken ct)
    {
        using var span = trace.Open(Trace.Request, traceParent);
        var traced = trace.Enabled;
        var sentAt = traced ? Stopwatch.GetTimestamp() : 0;
        var chunks = 0;
        long bytesIn = 0;
        var firstToken = false;
        var escape = Specials?.Invoke();
        var body = wire.Body(request, imageCache, OnImageUnavailable, escape, CacheKey?.Invoke());
        if (traced)
        {
            span.Set("bytes_out", Encoding.UTF8.GetByteCount(body));
            if (trace.TakeResume()) span.Set("after_resume", 1);
        }
        //tee the same string that becomes the body, so the log is diffable against what the server received
        if (wireLog is not null)
        {
            try { wireLog.Record(body); }
            catch (Exception) { } //fail-open, a debug instrument must never end a turn
        }
        var login = new RequestLogin();
        HttpResponseMessage resp;
        try { resp = await SendOnceAsync(body, request.Model, login, ct); }
        finally
        {
            if (traced && login.BeforeSend) span.Set("logged_in_first", 1);   //the time to first byte then holds the login, and a send that failed after it still shows it
        }
        string? errBody = null;
        //one retry of a refused bearer or client at most, on the status alone and before a byte of the stream, so nothing the model said is ever asked twice
        if ((int)resp.StatusCode is 401 or 403 or 426)
        {
            errBody = await resp.Content.ReadAsStringAsync(ct);
            if (await RetryAsync((int)resp.StatusCode, errBody, login, ct))
            {
                if (traced) span.Set("retried", 1);   //the time to first byte then holds the refusal, the retry and any login
                resp.RequestMessage?.Dispose();
                resp.Dispose();
                errBody = null;
                resp = await SendOnceAsync(body, request.Model, login, ct);
            }
        }

        using var _ = resp;
        using var sent = resp.RequestMessage;
        if (traced) span.Set("ttfb_us", Micros(sentAt));
        if (!resp.IsSuccessStatusCode)
        {
            //parse the whole body before truncating, the trailing n_ctx field sits past the display limit
            errBody ??= await resp.Content.ReadAsStringAsync(ct);
            var display = $"endpoint {NowName} returned {(int)resp.StatusCode}: {Truncate(ServerSaid(errBody), SaidMax)}";
            //the server answered, so the status travels typed, no caller re-reads it out of the display string
            throw wire.Refused(request, (int)resp.StatusCode, errBody, display)
                ?? new GattoHttpStatusException(display, (int)resp.StatusCode, errBody);
        }

        var reader = wire.Reader(request, escape);
        string? served = null;
        var servedSeen = false;
        var yieldedDelta = false;
        var stream = await resp.Content.ReadAsStreamAsync(ct);

        //an IO failure ends the turn as Truncated, a cancelled token propagates
        await using var enumerator = SseReader.ReadDataPayloads(stream, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            string payload;
            var streamDied = false;
            try
            {
                if (!await enumerator.MoveNextAsync()) break;
                payload = enumerator.Current;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) //server aborted or the network died mid-stream
            {
                streamDied = true;
                payload = "";
            }
            if (streamDied)
            {
                yield return new StreamEvent.Truncated();
                yield break;
            }

            if (traced)
            {
                chunks++;
                bytesIn += Encoding.UTF8.GetByteCount(payload);
            }
            if (payload == "[DONE]") continue;
            JsonDocument? doc = null;
            var malformed = false;
            try { doc = JsonDocument.Parse(payload); }
            catch (JsonException) { malformed = true; }
            if (malformed)
            {
                //degrade rather than crash, a garbled chunk ends the turn as truncation
                yield return new StreamEvent.Truncated();
                yield break;
            }
            using var _doc = doc!;

            //the wire buffers the payload's events, and a shape oddity hands on none of them
            var chunkEvents = new List<StreamEvent>();
            reader.Read(doc!.RootElement, chunkEvents);

            //the first name the provider answers under, raised once per request so an answer under the asked name takes a rename back, and recorded only when it differs
            if (ReadsServedName && !servedSeen && reader.ModelSeen is { Length: > 0 } servedName && !servedName.Any(char.IsControl))
            {
                servedSeen = true;
                if (!string.Equals(servedName, request.Model, StringComparison.Ordinal)) served = servedName;
                try { OnServed?.Invoke(request.Model, servedName); }
                catch (Exception) { }   //a screen's handler never fails the stream
            }

            //the first token is the first thing the model wrote, a tool call included, since an agent round often opens with one
            if (traced && !firstToken && chunkEvents.Exists(e => e is StreamEvent.TextDelta or StreamEvent.ReasoningDelta or StreamEvent.ToolCallDelta))
            {
                firstToken = true;
                span.Set("ttft_us", Micros(sentAt));
            }

            if (reader.Failed)
            {
                var sentence = $"endpoint {NowName}: {Truncate(ServerSaid(reader.FailedPayload ?? payload), SaidMax)}";
                //nothing the model said reached a screen, so the request failed as a refused one does
                if (!yieldedDelta && !chunkEvents.Exists(IsDelta))
                    throw new GattoHttpStatusException(sentence, (int)resp.StatusCode, reader.FailedPayload ?? payload);
                foreach (var e in chunkEvents) yield return e;
                yield return new StreamEvent.Truncated(sentence) { Body = reader.FailedPayload ?? payload };
                yield break;
            }

            foreach (var e in chunkEvents)
            {
                if (IsDelta(e)) yieldedDelta = true;
                yield return e;
            }
        }

        if (traced)
        {
            span.Set("chunks", chunks);
            span.Set("bytes_in", bytesIn);
            if (reader.Usage is { } counted)
            {
                span.Set("prompt_tokens", counted.PromptTokens);
                span.Set("completion_tokens", counted.CompletionTokens);
            }
            if (reader.Timings is { } timings) SetTimings(span, timings);
        }

        if (!reader.Ended)
        {
            //a stream that never reached its own end was cut short, discard the partial tool calls
            yield return new StreamEvent.Truncated();
            yield break;
        }

        foreach (var call in reader.Calls)
            yield return new StreamEvent.ToolCallReady(call);
        if (reader.UsageRaw is { } reported && OnUsage is { } onUsage)
        {
            try { onUsage(reported); }
            catch (Exception) { }   //fail-open, the footer's feed must never end a turn
        }
        yield return new StreamEvent.Finished(reader.FinishReason, reader.Usage, reader.Timings, served, reader.Items);
    }

    private static bool IsDelta(StreamEvent e) => e is StreamEvent.TextDelta or StreamEvent.ReasoningDelta or StreamEvent.ToolCallDelta;

    private static long Micros(long since) => (Stopwatch.GetTimestamp() - since) * 1_000_000 / Stopwatch.Frequency;

    //the four timings the reader joins on, copied as the server sent them and never converted to gatto's clock
    private static void SetTimings(Span span, string timings)
    {
        try
        {
            using var doc = JsonDocument.Parse(timings);
            foreach (var key in TracedTimings)
                if (doc.RootElement.TryGetProperty(key, out var v)) span.Set(key, v);
        }
        catch (JsonException) { }
    }

    private static readonly string[] TracedTimings = ["cache_n", "prompt_n", "prompt_ms", "predicted_ms"];

    //one send of the body, its headers asked of the endpoint each time, so a resend carries what a refresh just stored
    private async Task<HttpResponseMessage> SendOnceAsync(string body, string model, RequestLogin login, CancellationToken ct)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}{wire.Path}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        try
        {
            await AuthorizeLoggedInAsync(msg, login, ct);
            return await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            msg.Dispose();
            throw new GattoConnectionException(DownMessage(model));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            msg.Dispose();
            //a connect timeout throws an OCE rather than HttpRequestException, so only a cancel the caller did not ask for becomes the connection error
            throw new GattoConnectionException(DownMessage(model));
        }
        catch
        {
            msg.Dispose();
            throw;
        }
    }

    //the extension's word on a refused request, then on a 401 it did not fix the login in place, and true sends the request once more
    private async Task<bool> RetryAsync(int status, string errBody, RequestLogin login, CancellationToken ct)
    {
        if (Now.Retry is { } retry)
        {
            bool again;
            try
            {
                //on the pool under the header bound, since a script can block before it returns its task or ignore the token
                again = await Task.Run(() => retry(status, errBody, ct), ct).WaitAsync(EndpointAuth.HeaderBound, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (TimeoutException)
            {
                throw new GattoConnectionException($"endpoint {NowName}: its extension did not answer the retry in time");
            }
            catch (Exception ex) { throw new GattoConnectionException(ex.Message); }
            if (again) return true;
        }
        //a bearer refused right after a login in place ends with the provider's sentence, never a second code
        if (status != 401 || LoginInPlace is not { } inPlace || login.Spent) return false;
        login.Spent = true;
        try { return await inPlace(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new GattoConnectionException(ex.Message); }
    }

    //one login in place per request, whichever step ran it, and whether it ran before the first send
    private sealed class RequestLogin
    {
        public bool Spent;
        public bool BeforeSend;
    }

    //an endpoint with a login is asked before its headers, so nothing leaves without a bearer, and a callback that dropped its login is asked once more after one
    private async Task AuthorizeLoggedInAsync(HttpRequestMessage msg, RequestLogin login, CancellationToken ct)
    {
        if (Now.Login is null)
        {
            await AuthorizeAsync(msg, ct);
            return;
        }
        if (!login.Spent && !await LoggedInAsync(ct)) await LoginFirstAsync(login, ct);
        GattoConnectionException failed;
        try
        {
            await AuthorizeAsync(msg, ct);
            return;
        }
        catch (GattoConnectionException ex) when (!login.Spent) { failed = ex; }
        if (await LoggedInAsync(ct)) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        await LoginFirstAsync(login, ct);
        await AuthorizeAsync(msg, ct);
    }

    //only false is logged out, a throw or a timeout fails the turn, since a store that will not read would ask for a login on every prompt
    private async Task<bool> LoggedInAsync(CancellationToken ct)
    {
        if (Now.LoggedIn is not { } check) return true;
        try
        {
            return await Task.Run(check, ct).WaitAsync(EndpointAuth.HeaderBound, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException)
        {
            throw new GattoConnectionException($"endpoint {NowName}: its extension did not answer in time");
        }
        catch (Exception ex) { throw new GattoConnectionException(ex.Message); }
    }

    //the session's login rows, or on -p the line that names the login, and a login that did not finish sends nothing
    private async Task LoginFirstAsync(RequestLogin login, CancellationToken ct)
    {
        if (LoginInPlace is not { } inPlace)
            throw new GattoConnectionException($"endpoint {NowName}: not logged in; run gatto -e {NowName} and log in once");
        login.Spent = true;
        login.BeforeSend = true;
        bool done;
        try { done = await inPlace(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new GattoConnectionException(ex.Message); }
        if (!done) throw new GattoConnectionException($"endpoint {NowName}: not logged in");
    }

    //add the endpoint's credential to the request, its header callback first, then ApiKey, then KeyEnv, and no header at all when none is set
    private Task AuthorizeAsync(HttpRequestMessage msg, CancellationToken ct) => EndpointAuth.ApplyAsync(msg, Now, NowName, ct);

    //the prompt this request renders to, counted by llama-server's template and tokenizer from the chat call's own body, null when the server answers no count
    public Task<int?> CountInputTokensAsync(ChatRequest request, CancellationToken ct) =>
        wire is not ChatWire
            ? Task.FromResult<int?>(null)
            : CountAsync("/v1/chat/completions/input_tokens", wire.Body(request, imageCache, null, Specials?.Invoke(), null),
                root => root.TryGetProperty("input_tokens", out var n) && n.TryGetInt32(out var v) ? v : null, ct);

    //one part's text counted by the server's tokenizer, with no special tokens added and none parsed, null when the server answers no count
    public Task<int?> TokenizeCountAsync(string text, CancellationToken ct) =>
        wire is not ChatWire
            ? Task.FromResult<int?>(null)
            : CountAsync("/tokenize",
                JsonSerializer.Serialize(new { content = text, add_special = false, parse_special = false }),
                root => root.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Array ? t.GetArrayLength() : null, ct);

    //one counting call under the probe deadline, so a /context can never hang on a server that does not answer
    private async Task<int?> CountAsync(string path, string body, Func<JsonElement, int?> read, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeDeadline);
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}{path}")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            await AuthorizeAsync(msg, cts.Token);
            using var resp = await http.SendAsync(msg, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            return read(doc.RootElement);
        }
        catch (Exception) { return null; }
    }

    public async Task<int?> TryGetContextLengthAsync(CancellationToken ct = default)
    {
        //a cloud endpoint is not a llama-server and has no /props, its window comes from its configuration
        if (CloudEndpoint.Is(Now)) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeDeadline);
            //authorize this probe too, llama-server's --api-key middleware guards /props and a 401 would read as unknown
            using var probe = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/props");
            await AuthorizeAsync(probe, cts.Token);
            using var resp = await http.SendAsync(probe, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            return doc.RootElement.TryGetProperty("default_generation_settings", out var g)
                && g.ValueKind == JsonValueKind.Object
                && g.TryGetProperty("n_ctx", out var n) && n.ValueKind == JsonValueKind.Number
                && n.TryGetInt32(out var v) ? v : null;
        }
        catch (Exception) { return null; }
    }

    //the server's own sentence pulled out of the JSON envelope, display only (the raw body still goes on the typed exception)
    internal static string ServerSaid(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            //providers differ in case and nesting, so error.message, a bare error, a top-level message and a detail are all looked for, any case
            if (doc.RootElement.ValueKind is JsonValueKind.Object)
            {
                if (Prop(doc.RootElement, "error") is { } err)
                {
                    if (err.ValueKind is JsonValueKind.String
                        && err.GetString() is { Length: > 0 } flat) return flat;
                    if (err.ValueKind is JsonValueKind.Object
                        && Prop(err, "message") is { ValueKind: JsonValueKind.String } m
                        && m.GetString() is { Length: > 0 } text) return text;
                }
                if (Prop(doc.RootElement, "message") is { ValueKind: JsonValueKind.String } top
                    && top.GetString() is { Length: > 0 } said) return said;
                if (Prop(doc.RootElement, "detail") is { ValueKind: JsonValueKind.String } detail
                    && detail.GetString() is { Length: > 0 } detailed) return detailed;
            }
        }
        catch (JsonException) { } //not JSON, the body itself is the only evidence there is
        return body;
    }

    //the first property whose name matches ignoring case, an exact match wins when both spellings are present
    private static JsonElement? Prop(JsonElement o, string name)
    {
        if (o.TryGetProperty(name, out var exact)) return exact;
        foreach (var p in o.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private const int SaidMax = 400;   //a provider's sentence ends with the request id its support asks for

    //a cut ends in three dots, so the reader knows the server's sentence went on. plain ASCII, since this text is not drawn through the glyph table
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    //per-client image cache, a client lives as long as the session and that is the scope prefix stability needs
    private readonly ImageCache imageCache = new();

    //raised when an attached image can't be sent, the caller prints a line and the request takes a text stub
    public Action<string>? OnImageUnavailable { get; set; }

    //the raw usage of each finished request, once and at the end, so a run_agent child on this client feeds it too
    public Action<JsonElement>? OnUsage { get; set; }

    //the requested id and the name the provider answered under, once per request that names one, equal names included, a run_agent child's requests too
    public Action<string, string>? OnServed { get; set; }

    //off for a server gatto runs, which answers under its file name and not the id the request names
    public bool ReadsServedName { get; set; }

    //the login rows run again in the session after a 401 the refresh could not fix, true when the user logged in. null on -p, which keeps its line
    public Func<CancellationToken, Task<bool>>? LoginInPlace { get; set; }

    //the special tokens of the model this client talks to, asked at each request so a model switch is seen. null sends every text as it is, the case of a server whose vocabulary gatto cannot read
    public Func<SpecialTokenEscape?>? Specials { get; set; }

    //a key the provider may cache the prompt under, constant for the session and outside the prompt, null sends none
    public Func<string?>? CacheKey { get; set; }
}
