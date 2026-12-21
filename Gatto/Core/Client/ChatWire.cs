using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gatto.Core.Client;

//chat completions, the wire every local server and most providers speak
internal sealed class ChatWire(bool returnProgress) : IWire
{
    public string Path => "/v1/chat/completions";

    public string Body(ChatRequest request, ImageCache images, Action<string>? onImageUnavailable, SpecialTokenEscape? escape, string? cacheKey) =>
        BuildBody(request, images, onImageUnavailable, returnProgress, escape);

    public IWireReader Reader(ChatRequest request, SpecialTokenEscape? escape) => new ChatReader(escape);

    public GattoHttpStatusException? Refused(ChatRequest request, int status, string body, string display)
    {
        if (status == 400 && TryParseContextOverflow(body, out var np, out var nc))
            return new GattoContextOverflowException(display, np, nc, status, body);
        //llama-server refuses every request with tools for a template it can't parse tool calls from, so the turn ends naming the model and not the parser
        if (status == 400 && request.Tools is { Count: > 0 } && body.Contains(NoToolParser, StringComparison.Ordinal))
            return new GattoHttpStatusException(
                $"model {request.Model} has a chat template that cannot carry tools: llama-server could not build a tool-call parser for it, so gatto cannot use this model",
                status, body);
        return null;
    }

    //llama-server's words when its jinja tool-call parser can't be built for the model's template
    private const string NoToolParser = "Unable to generate parser for this template";

    private sealed class ChatReader(SpecialTokenEscape? escape) : IWireReader
    {
        private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Args)> pending = new();

        public bool Ended => FinishReason is not null;
        public bool Failed { get; private set; }
        public string? FailedPayload { get; private set; }
        public string? ModelSeen { get; private set; }
        public string? FinishReason { get; private set; }
        public Usage? Usage { get; private set; }
        public JsonElement? UsageRaw { get; private set; }
        public string? Timings { get; private set; }
        public string? Items => null;

        public IReadOnlyList<ToolCall> Calls =>
            [.. pending.Values.Select(acc => new ToolCall(acc.Id, acc.Name, escape is null ? acc.Args.ToString() : escape.MendJson(acc.Args.ToString())))];

        public void Read(JsonElement root, List<StreamEvent> into)
        {
            ModelSeen = null;
            //a prefill chunk has prompt_progress and no delta, so read it here before the choices check skips it
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("prompt_progress", out var pp) && pp.ValueKind == JsonValueKind.Object
                && pp.TryGetProperty("total", out var ppTotal) && ppTotal.ValueKind == JsonValueKind.Number
                && pp.TryGetProperty("processed", out var ppDone) && ppDone.ValueKind == JsonValueKind.Number
                && ppTotal.TryGetInt64(out var promptTotal) && ppDone.TryGetInt64(out var promptDone))
                into.Add(new StreamEvent.PromptProgress(promptTotal, promptDone));

            //the chunk's events are buffered, so a shape oddity anywhere in it hands on none of them
            var chunkEvents = new List<StreamEvent>();
            try
            {
                //a server that fails part way, llama-server among them, sends its error as a chunk, so the turn ends on the server's own sentence
                if (root.TryGetProperty("error", out var fail)
                    && (fail.ValueKind == JsonValueKind.Object && fail.EnumerateObject().Any() || fail.ValueKind == JsonValueKind.String && fail.GetString() is { Length: > 0 }))
                {
                    Failed = true;
                    FailedPayload = root.GetRawText();
                }
                if (root.TryGetProperty("model", out var sm) && sm.ValueKind == JsonValueKind.String) ModelSeen = sm.GetString();
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    //the whole object is kept for OnUsage, a provider's limits and cost sit beside the two counts the loop reads
                    UsageRaw = u.Clone();
                    Usage = new Usage(
                        u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
                        u.TryGetProperty("completion_tokens", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                        u.TryGetProperty("prompt_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object
                            && d.TryGetProperty("cached_tokens", out var cachedN) && cachedN.ValueKind == JsonValueKind.Number ? cachedN.GetInt32() : null);
                }

                //the server's timings arrive in the same final chunk and stay raw JSON, gatto has no opinion on their shape
                if (root.TryGetProperty("timings", out var tm) && tm.ValueKind == JsonValueKind.Object)
                    Timings = tm.GetRawText();

                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    return;
                var choice = choices[0];
                if (choice.ValueKind != JsonValueKind.Object) return;

                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    //a local server streams thinking as reasoning_content and a gateway as reasoning, and only the first non-empty one becomes an event
                    if ((NonEmptyText(delta, "reasoning_content") ?? NonEmptyText(delta, "reasoning")) is { } rs)
                        chunkEvents.Add(new StreamEvent.ReasoningDelta(rs));
                    if (delta.TryGetProperty("content", out var t) &&
                        t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } ts)
                        chunkEvents.Add(new StreamEvent.TextDelta(ts));
                    if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    {
                        var sawFragment = false;
                        var touched = new List<int>();
                        foreach (var call in calls.EnumerateArray())
                        {
                            sawFragment = true;
                            if (call.ValueKind != JsonValueKind.Object) continue;
                            if (!call.TryGetProperty("index", out var indexProp) || indexProp.ValueKind != JsonValueKind.Number)
                                continue;
                            var idx = indexProp.GetInt32();
                            if (!touched.Contains(idx)) touched.Add(idx);
                            if (!pending.TryGetValue(idx, out var acc)) acc = ("", "", new StringBuilder());
                            if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                                acc.Id = id.GetString()!;
                            if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                            {
                                if (fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                                    acc.Name += n.GetString();
                                if (fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String)
                                    acc.Args.Append(a.GetString());
                            }
                            pending[idx] = acc;
                        }

                        //one event per call the chunk touched, so a row takes its own call's fragments in whatever order they arrive
                        foreach (var idx in touched)
                        {
                            var acc = pending[idx];
                            chunkEvents.Add(new StreamEvent.ToolCallDelta(
                                acc.Name.Length > 0 ? acc.Name : null,
                                acc.Args.Length > 0 ? acc.Args.ToString() : null, idx));
                        }
                        if (sawFragment && touched.Count == 0)
                        {
                            chunkEvents.Add(new StreamEvent.ToolCallDelta());
                        }
                    }
                }

                if (choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String)
                    FinishReason = f.GetString();
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                return;
            }
            into.AddRange(chunkEvents);
        }
    }

    private static string? NonEmptyText(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    //true only for llama.cpp's exceed_context_size_error, counts come from the fields or the first two integers of the message, false for anything unparseable
    private static bool TryParseContextOverflow(string body, out int? promptTokens, out int? contextSize)
    {
        promptTokens = null; contextSize = null;
        if (body.Length > 4096) return false;   //bounded parse, real llama.cpp bodies are about 250 chars
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object)
                return false;
            if (!err.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String
                || t.GetString() != "exceed_context_size_error")
                return false;
            if (err.TryGetProperty("n_prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number)
                promptTokens = p.GetInt32();
            if (err.TryGetProperty("n_ctx", out var c) && c.ValueKind == JsonValueKind.Number)
                contextSize = c.GetInt32();
            if ((promptTokens is null || contextSize is null)
                && err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                && m.GetString() is { } msg)
            {
                var nums = Regex.Matches(msg, "[0-9]+");
                if (nums.Count >= 2)
                {
                    promptTokens ??= int.TryParse(nums[0].Value, out var a) ? a : null;
                    contextSize ??= int.TryParse(nums[1].Value, out var b) ? b : null;
                }
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string BuildBody(ChatRequest request, ImageCache images, Action<string>? onImageUnavailable,
        bool returnProgress, SpecialTokenEscape? escape)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("model", request.Model);
            w.WriteBoolean("stream", true);
            w.WriteStartObject("stream_options");
            w.WriteBoolean("include_usage", true);
            w.WriteEndObject();
            //when asked, llama-server streams prompt_progress during prefill
            if (returnProgress) w.WriteBoolean("return_progress", true);
            w.WriteStartArray("messages");
            foreach (var m in request.Messages)
            {
                //skip an assistant message with no content and no tool calls, llama.cpp 400s it on replay and the session stays wedged
                if (m.Role == "assistant" && m.Content is null && m.ToolCalls is not { Count: > 0 })
                    continue;
                //skip an empty system message, a raw role with no source keeps the record and no model was measured on an empty system turn
                if (m.Role == "system" && string.IsNullOrEmpty(m.Content))
                    continue;
                //one message, one writer
                RequestJson.WriteMessage(w, m, images, onImageUnavailable, escape);
            }
            w.WriteEndArray();
            if (request.Tools is { Count: > 0 })
            {
                w.WriteStartArray("tools");
                foreach (var t in request.Tools) RequestJson.WriteTool(w, t, escape);
                w.WriteEndArray();
                if (request.ToolChoice is { } choice) w.WriteString("tool_choice", choice);
            }

            //shallow merge with body winning, harness keys (model, messages, stream, tools) never yield to an override
            var overrides = new Dictionary<string, JsonElement>();
            MergeOverrideProps(overrides, request.SamplingOverrides, nameof(request.SamplingOverrides));
            MergeOverrideProps(overrides, request.BodyOverrides, nameof(request.BodyOverrides));
            foreach (var (key, value) in overrides)
            {
                //an override of return_progress, or of a tool_choice the request set, would write the key twice
                if (ReservedBodyKeys.Contains(key) || (returnProgress && key == "return_progress")
                    || (request.ToolChoice is not null && request.Tools is { Count: > 0 } && key == "tool_choice")) continue;
                w.WritePropertyName(key);
                value.WriteTo(w);
            }

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static readonly HashSet<string> ReservedBodyKeys =
        new(StringComparer.Ordinal) { "model", "messages", "stream", "stream_options", "tools" };

    private static void MergeOverrideProps(Dictionary<string, JsonElement> merged, JsonElement? overrideElement, string paramName)
    {
        if (overrideElement is not { } el) return;
        if (el.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"ChatRequest.{paramName} must be a JSON object, got {el.ValueKind}", paramName);
        foreach (var prop in el.EnumerateObject())
            merged[prop.Name] = prop.Value;
    }
}
