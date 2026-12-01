using System.Text;
using System.Text.Json;

namespace Gatto.Core.Client;

//how a request becomes a responses api body, rebuilt from the records on every request so the same records always give the same bytes
internal static class ResponsesBody
{
    //keys the wire owns, which no override may write
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
        { "model", "instructions", "input", "tools", "stream", "store", "include", "prompt_cache_key" };

    public static string Build(ChatRequest request, ImageCache images, Action<string>? onImageUnavailable,
        SpecialTokenEscape? escape, string? cacheKey)
    {
        var messages = request.Messages;
        var outputs = Outputs(messages);
        var consumed = new HashSet<int>();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("model", request.Model);
            var start = 0;
            if (messages.Count > 0 && messages[0].Role == "system")
            {
                start = 1;
                //an empty instructions string is refused by the provider, so a prompt with no text sends none
                if (!string.IsNullOrEmpty(messages[0].Content)) w.WriteString("instructions", RequestJson.Text(messages[0].Content!, escape));
            }
            w.WriteStartArray("input");
            for (var i = start; i < messages.Count; i++)
            {
                var m = messages[i];
                switch (m.Role)
                {
                    case "system":
                        if (!string.IsNullOrEmpty(m.Content)) WriteMessage(w, "developer", m.Content!, escape);
                        break;
                    case "user":
                        WriteUser(w, m, images, onImageUnavailable, escape);
                        break;
                    case "assistant":
                        WriteAssistant(w, m, i, outputs, consumed, messages, escape);
                        break;
                    case "tool":
                        if (!consumed.Contains(i)) WriteOutput(w, m, escape);
                        break;
                }
            }
            w.WriteEndArray();
            if (request.Tools is { Count: > 0 })
            {
                w.WriteStartArray("tools");
                foreach (var t in request.Tools) WriteTool(w, t, escape);
                w.WriteEndArray();
                if (request.ToolChoice is { } choice) w.WriteString("tool_choice", choice);
            }
            w.WriteBoolean("stream", true);
            w.WriteBoolean("store", false);
            w.WriteStartArray("include");
            w.WriteStringValue("reasoning.encrypted_content");
            w.WriteEndArray();
            if (cacheKey is not null) w.WriteString("prompt_cache_key", cacheKey);
            var overrides = new Dictionary<string, JsonElement>();
            Merge(overrides, request.SamplingOverrides);
            Merge(overrides, request.BodyOverrides);
            foreach (var (key, value) in overrides)
            {
                if (Reserved.Contains(key) || (key == "tool_choice" && request.ToolChoice is not null && request.Tools is { Count: > 0 })) continue;
                w.WritePropertyName(key);
                value.WriteTo(w);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    //each tool result by the call it answers, the first one only, so a call is followed by its own output
    private static Dictionary<string, int> Outputs(IReadOnlyList<ChatMessage> messages)
    {
        var byCall = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
            if (messages[i].Role == "tool" && messages[i].ToolCallId is { } id) byCall.TryAdd(id, i);
        return byCall;
    }

    private static void WriteMessage(Utf8JsonWriter w, string role, string text, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("role", role);
        w.WriteStartArray("content");
        w.WriteStartObject();
        w.WriteString("type", "input_text");
        w.WriteString("text", RequestJson.Text(text, escape));
        w.WriteEndObject();
        w.WriteEndArray();
        w.WriteEndObject();
    }

    //the text, then per image its label and the picture, or the stub in the picture's slot when the file is gone
    private static void WriteUser(Utf8JsonWriter w, ChatMessage m, ImageCache images, Action<string>? onImageUnavailable, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("role", "user");
        w.WriteStartArray("content");
        InputText(w, m.Content ?? "", escape);
        if (m.Images is { Count: > 0 } imgs)
            for (var i = 0; i < imgs.Count; i++)
            {
                var label = RequestJson.ImageLabel(i, imgs.Count, imgs[i].Name);
                if (images.DataUri(imgs[i], onImageUnavailable) is { } uri)
                {
                    InputText(w, label, escape);
                    w.WriteStartObject();
                    w.WriteString("type", "input_image");
                    w.WriteString("image_url", uri);
                    w.WriteEndObject();
                }
                else InputText(w, RequestJson.UnavailableText(label, m.By is not null), escape);
            }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void InputText(Utf8JsonWriter w, string text, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "input_text");
        w.WriteString("text", RequestJson.Text(text, escape));
        w.WriteEndObject();
    }

    //the stored items in order with gatto's text and calls filled in, or the text then the calls when the round kept none
    private static void WriteAssistant(Utf8JsonWriter w, ChatMessage m, int at, Dictionary<string, int> outputs, HashSet<int> consumed,
        IReadOnlyList<ChatMessage> messages, SpecialTokenEscape? escape)
    {
        var text = m.Content is { Length: > 0 } c ? c : null;
        var calls = m.ToolCalls ?? [];
        if (text is null && calls.Count == 0) return;
        var sent = new HashSet<string>(StringComparer.Ordinal);
        var textPending = text is not null;
        if (m.OutputItems is { } stored && Parse(stored) is { } doc)
        {
            using (doc)
            {
                var hasMessageStub = doc.RootElement.EnumerateArray().Any(e => TypeOf(e) == "message");
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    switch (TypeOf(item))
                    {
                        case "reasoning":
                            w.WriteRawValue(item.GetRawText());
                            break;
                        case "message":
                            if (!textPending) break;
                            WriteReply(w, text!, item.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String ? phase.GetString() : null, escape);
                            textPending = false;
                            break;
                        case "function_call":
                            if (!hasMessageStub && textPending) { WriteReply(w, text!, null, escape); textPending = false; }
                            if (item.TryGetProperty("call_id", out var id) && id.ValueKind == JsonValueKind.String
                                && calls.FirstOrDefault(tc => tc.Id == id.GetString()) is { } call && sent.Add(call.Id))
                                WriteCall(w, call, at, outputs, consumed, messages, escape);
                            break;
                    }
                }
            }
        }
        if (textPending) WriteReply(w, text!, null, escape);
        foreach (var call in calls)
            if (sent.Add(call.Id)) WriteCall(w, call, at, outputs, consumed, messages, escape);
    }

    private static JsonDocument? Parse(string items)
    {
        try
        {
            var doc = JsonDocument.Parse(items);
            if (doc.RootElement.ValueKind == JsonValueKind.Array) return doc;
            doc.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private static string? TypeOf(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    private static void WriteReply(Utf8JsonWriter w, string text, string? phase, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("role", "assistant");
        w.WriteStartArray("content");
        w.WriteStartObject();
        w.WriteString("type", "output_text");
        w.WriteString("text", RequestJson.Text(text, escape));
        w.WriteEndObject();
        w.WriteEndArray();
        if (phase is not null) w.WriteString("phase", phase);
        w.WriteEndObject();
    }

    //a call and then its own result when one was recorded after it, the order the provider answers
    private static void WriteCall(Utf8JsonWriter w, ToolCall call, int at, Dictionary<string, int> outputs, HashSet<int> consumed,
        IReadOnlyList<ChatMessage> messages, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "function_call");
        w.WriteString("call_id", call.Id);
        w.WriteString("name", call.Name);
        w.WriteString("arguments", escape is null ? call.ArgumentsJson : escape.EscapeJson(call.ArgumentsJson));
        w.WriteEndObject();
        if (outputs.TryGetValue(call.Id, out var index) && index > at && consumed.Add(index)) WriteOutput(w, messages[index], escape);
    }

    private static void WriteOutput(Utf8JsonWriter w, ChatMessage m, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "function_call_output");
        w.WriteString("call_id", m.ToolCallId ?? "");
        w.WriteString("output", RequestJson.Text(m.Content ?? "", escape));
        w.WriteEndObject();
    }

    private static void WriteTool(Utf8JsonWriter w, ToolSpec t, SpecialTokenEscape? escape)
    {
        w.WriteStartObject();
        w.WriteString("type", "function");
        w.WriteString("name", t.Name);
        w.WriteString("description", RequestJson.Text(t.Description, escape));
        w.WritePropertyName("parameters");
        var schema = escape is null ? null : t.ParametersSchema.GetRawText();
        if (schema is not null && escape!.EscapeJson(schema) is var escaped && !ReferenceEquals(escaped, schema)) w.WriteRawValue(escaped);
        else t.ParametersSchema.WriteTo(w);
        w.WriteBoolean("strict", false);   //the value the provider was measured with, strict true is untested
        w.WriteEndObject();
    }

    private static void Merge(Dictionary<string, JsonElement> merged, JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } el) return;
        foreach (var prop in el.EnumerateObject()) merged[prop.Name] = prop.Value;
    }
}
