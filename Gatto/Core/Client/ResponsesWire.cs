using System.Text;
using System.Text.Json;

namespace Gatto.Core.Client;

//the responses api, for a provider that serves nothing else, with the round's output items kept for the next request
internal sealed class ResponsesWire : IWire
{
    public string Path => "/responses";

    public string Body(ChatRequest request, ImageCache images, Action<string>? onImageUnavailable, SpecialTokenEscape? escape, string? cacheKey) =>
        ResponsesBody.Build(request, images, onImageUnavailable, escape, cacheKey);

    public IWireReader Reader(ChatRequest request, SpecialTokenEscape? escape) => new ResponsesReader(escape);

    public GattoHttpStatusException? Refused(ChatRequest request, int status, string body, string display) => null;

    private sealed class ResponsesReader(SpecialTokenEscape? escape) : IWireReader
    {
        private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Args)> calls = new();
        private readonly SortedDictionary<int, string> items = new();
        private readonly HashSet<int> finished = new();
        private int messages;
        private bool texted;
        private int summaryParts;

        public bool Ended { get; private set; }
        public bool Failed { get; private set; }
        public string? FailedPayload { get; private set; }
        public string? ModelSeen { get; private set; }
        public string? FinishReason { get; private set; }
        public Usage? Usage { get; private set; }
        public JsonElement? UsageRaw { get; private set; }
        public string? Timings => null;

        //only the calls the provider closed, so a stream that ends mid-call hands none of it on
        public IReadOnlyList<ToolCall> Calls =>
            [.. calls.Where(p => finished.Contains(p.Key)).Select(p => p.Value).Select(c => new ToolCall(c.Id, c.Name, escape is null ? c.Args.ToString() : escape.MendJson(c.Args.ToString())))];

        public string? Items => items.Count == 0 ? null : "[" + string.Join(",", items.Values) + "]";

        public void Read(JsonElement root, List<StreamEvent> into)
        {
            ModelSeen = null;
            //the payload's events are buffered, so a shape oddity anywhere in it hands on none of them
            var events = new List<StreamEvent>();
            try
            {
                if (root.ValueKind != JsonValueKind.Object || Text(root, "type") is not { } type) return;
                switch (type)
                {
                    case "response.created":
                        if (root.TryGetProperty("response", out var created) && created.ValueKind == JsonValueKind.Object)
                            ModelSeen = Text(created, "model");
                        break;
                    case "response.output_text.delta":
                        if (Text(root, "delta") is { Length: > 0 } text)
                        {
                            events.Add(new StreamEvent.TextDelta(text));
                            texted = true;
                        }
                        break;
                    case "response.reasoning_summary_part.added":
                        //two summaries, in one item or in two, would otherwise run together
                        if (summaryParts++ > 0) events.Add(new StreamEvent.ReasoningDelta("\n\n"));
                        break;
                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        if (Text(root, "delta") is { Length: > 0 } thought) events.Add(new StreamEvent.ReasoningDelta(thought));
                        break;
                    case "response.output_item.added":
                        Added(root, events);
                        break;
                    case "response.function_call_arguments.delta":
                        var at = root.GetProperty("output_index").GetInt32();
                        if (calls.TryGetValue(at, out var open) && Text(root, "delta") is { } fragment)
                        {
                            open.Args.Append(fragment);
                            events.Add(new StreamEvent.ToolCallDelta(open.Name.Length > 0 ? open.Name : null, open.Args.ToString(), at));
                        }
                        break;
                    case "response.output_item.done":
                        Done(root);
                        break;
                    case "response.completed":
                    case "response.incomplete":
                        Completed(root, type == "response.incomplete");
                        break;
                    case "error":
                        Failed = true;
                        FailedPayload = root.GetRawText();
                        break;
                    case "response.failed":
                        Failed = true;
                        //the error object when there is one, else the response, whose error as plain text the sentence reader also takes
                        FailedPayload = root.TryGetProperty("response", out var failed) && failed.ValueKind == JsonValueKind.Object
                            ? failed.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error.GetRawText() : failed.GetRawText()
                            : root.GetRawText();
                        break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                return;
            }
            into.AddRange(events);
        }

        //a call opens with its id and name, and a second message's text is set apart from the first
        private void Added(JsonElement root, List<StreamEvent> events)
        {
            var at = root.GetProperty("output_index").GetInt32();
            var item = root.GetProperty("item");
            switch (Text(item, "type"))
            {
                case "function_call":
                    var name = Text(item, "name") ?? "";
                    calls[at] = (Text(item, "call_id") ?? "", name, new StringBuilder());
                    events.Add(new StreamEvent.ToolCallDelta(name.Length > 0 ? name : null, null, at));
                    break;
                case "message":
                    if (messages++ > 0 && texted) events.Add(new StreamEvent.TextDelta("\n\n"));
                    break;
            }
        }

        //the finished item is the one kept, since the provider fills a reasoning item's summary and ciphertext only by then
        private void Done(JsonElement root)
        {
            var at = root.GetProperty("output_index").GetInt32();
            var item = root.GetProperty("item");
            switch (Text(item, "type"))
            {
                case "function_call":
                    //a call the provider closed unfinished is never handed on, and nothing of it is kept
                    if (Text(item, "status") == "incomplete")
                    {
                        calls.Remove(at);
                        break;
                    }
                    var callId = Text(item, "call_id");
                    if (calls.TryGetValue(at, out var open))
                    {
                        if (Text(item, "arguments") is { } whole) open.Args.Clear().Append(whole);
                        calls[at] = (open.Id.Length > 0 ? open.Id : callId ?? "", open.Name.Length > 0 ? open.Name : Text(item, "name") ?? "", open.Args);
                    }
                    else calls[at] = (callId ?? "", Text(item, "name") ?? "", new StringBuilder(Text(item, "arguments") ?? ""));
                    items[at] = "{\"type\":\"function_call\",\"call_id\":" + JsonSerializer.Serialize(calls[at].Id) + "}";
                    finished.Add(at);
                    break;
                case "message":
                    items[at] = Text(item, "phase") is { } phase
                        ? "{\"type\":\"message\",\"phase\":" + JsonSerializer.Serialize(phase) + "}"
                        : "{\"type\":\"message\"}";
                    break;
                case "reasoning":
                    items[at] = WithoutStatus(item);
                    break;
            }
        }

        private void Completed(JsonElement root, bool incomplete)
        {
            Ended = true;
            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
            {
                incomplete |= Text(response, "status") == "incomplete";
                if (response.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    UsageRaw = u.Clone();
                    Usage = new Usage(
                        u.TryGetProperty("input_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
                        u.TryGetProperty("output_tokens", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                        u.TryGetProperty("input_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object
                            && d.TryGetProperty("cached_tokens", out var cached) && cached.ValueKind == JsonValueKind.Number ? cached.GetInt32() : null);
                }
            }
            FinishReason = incomplete ? "length" : finished.Count > 0 ? "tool_calls" : "stop";
        }

        //each property as the provider wrote it, so the stored item is the provider's own bytes less its status
        private static string WithoutStatus(JsonElement item) =>
            "{" + string.Join(",", item.EnumerateObject().Where(p => p.Name != "status")
                .Select(p => JsonSerializer.Serialize(p.Name) + ":" + p.Value.GetRawText())) + "}";

        private static string? Text(JsonElement o, string key) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
