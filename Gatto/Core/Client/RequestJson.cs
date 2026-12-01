using System.Text;
using System.Text.Json;

namespace Gatto.Core.Client;

//how one chat message becomes request JSON, a pure seam so prefix-stability checks can call it directly
public static class RequestJson
{
    //write one message into the in-flight request, conditional fields go in only when they apply and a reader must tolerate absence
    public static void WriteMessage(Utf8JsonWriter w, ChatMessage m,
        ImageCache? images = null, Action<string>? onUnavailable = null, SpecialTokenEscape? escape = null)
    {
        w.WriteStartObject();
        w.WriteString("role", m.Role);
        //no images keeps content a plain string and images become the parts array, so a missing cache must never drop them
        if (m.Images is { Count: > 0 } imgs)
            WriteContentParts(w, m.Content, imgs, images ?? new ImageCache(), onUnavailable, m.By is not null, escape);
        else if (m.Content is not null) w.WriteString("content", Text(m.Content, escape));
        //resend the assistant turn's reasoning, a model that conditions on prior thinking needs the channel again next turn
        if (m.ReasoningContent is not null) w.WriteString("reasoning_content", Text(m.ReasoningContent, escape));
        if (m.ToolCallId is not null) w.WriteString("tool_call_id", m.ToolCallId);
        if (m.ToolCalls is { Count: > 0 })
        {
            w.WriteStartArray("tool_calls");
            foreach (var tc in m.ToolCalls)
            {
                w.WriteStartObject();
                w.WriteString("id", tc.Id);
                w.WriteString("type", "function");
                w.WriteStartObject("function");
                w.WriteString("name", tc.Name);
                w.WriteString("arguments", escape is null ? tc.ArgumentsJson : escape.EscapeJson(tc.ArgumentsJson));
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    //the server reads a special token's text as the token wherever it stands in a message, so each one goes out broken when the model's vocabulary is known
    internal static string Text(string text, SpecialTokenEscape? escape) => escape is null ? text : escape.Escape(text);

    //the label sits immediately before its picture, and repeats the token the user's own message uses
    internal static string ImageLabel(int i, int n, string name) => $"image {i + 1} of {n}: {name}";

    //the stub names its picture, and a tool-read one points back to the tool
    internal static string UnavailableText(string label, bool toolRead) =>
        $"{label} — unavailable, not shown. It was {(toolRead ? "read" : "attached")} earlier and has since been "
        + "moved, deleted or changed. You cannot see it: do not describe it and do not "
        + "confuse it with any other image here; "
        + (toolRead ? "read_file reads it again." : "ask the user to attach it again.");

    //content as an OpenAI parts array, text first then one image_url per image, and a missing file becomes a text stub inside the array
    private static void WriteContentParts(Utf8JsonWriter w, string? text,
        IReadOnlyList<ImageRef> imgs, ImageCache cache, Action<string>? onUnavailable, bool toolRead, SpecialTokenEscape? escape)
    {
        w.WriteStartArray("content");
        w.WriteStartObject();
        w.WriteString("type", "text");
        w.WriteString("text", Text(text ?? "", escape));
        w.WriteEndObject();
        for (var i = 0; i < imgs.Count; i++)
        {
            var img = imgs[i];
            var uri = cache.DataUri(img, onUnavailable);
            var label = ImageLabel(i, imgs.Count, img.Name);
            w.WriteStartObject();
            if (uri is null)
            {
                //an unavailable image keeps its slot, dropping it would claim N images while the model counts N-1
                w.WriteString("type", "text");
                w.WriteString("text", Text(UnavailableText(label, toolRead), escape));
                w.WriteEndObject();
            }
            else
            {
                w.WriteString("type", "text");
                w.WriteString("text", Text(label, escape));
                w.WriteEndObject();

                w.WriteStartObject();
                w.WriteString("type", "image_url");
                w.WriteStartObject("image_url");
                w.WriteString("url", uri);
                w.WriteEndObject();
                w.WriteEndObject();
            }
        }
        w.WriteEndArray();
    }

    //one tool as the request advertises it, the one writer the body and the baseline's hash share
    public static void WriteTool(Utf8JsonWriter w, ToolSpec t, SpecialTokenEscape? escape = null)
    {
        w.WriteStartObject();
        w.WriteString("type", "function");
        w.WriteStartObject("function");
        w.WriteString("name", t.Name);
        w.WriteString("description", Text(t.Description, escape));
        w.WritePropertyName("parameters");
        //a schema's descriptions are text the template renders too, and a schema with no token keeps its bytes
        var schema = escape is null ? null : t.ParametersSchema.GetRawText();
        if (schema is not null && escape!.EscapeJson(schema) is var sent && !ReferenceEquals(sent, schema)) w.WriteRawValue(sent);
        else t.ParametersSchema.WriteTo(w);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    public static byte[] ToolBytes(ToolSpec t)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) WriteTool(w, t);
        return ms.ToArray();
    }

    //one message as a JSON string, for tests that check prefix stability without a client
    public static string SerialiseMessage(ChatMessage m,
        ImageCache? images = null, Action<string>? onUnavailable = null, SpecialTokenEscape? escape = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) WriteMessage(w, m, images, onUnavailable, escape);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
