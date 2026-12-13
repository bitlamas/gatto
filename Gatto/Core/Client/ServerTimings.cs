namespace Gatto.Core.Client;

//one request's prompt: what the server read, how long that took, and what the slot already held, null when it didn't say
internal sealed record PromptRead(int Tokens, double Ms, int? Cached);

//the server's own timings, one reader for every caller (dividing by the whole request would fold the prefill into a decode number)
internal static class ServerTimings
{
    //tokens per second summed over every reply that reported timings, an unreadable one counts the same as silence
    public static double? DecodeRate(IEnumerable<string?> timings)
    {
        double tokens = 0, ms = 0;
        foreach (var t in timings)
        {
            if (t is not { Length: > 0 }) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(t);
                if (doc.RootElement.TryGetProperty("predicted_n", out var n)
                    && doc.RootElement.TryGetProperty("predicted_ms", out var d)
                    && n.TryGetDouble(out var nv) && d.TryGetDouble(out var dv))
                {
                    tokens += nv;
                    ms += dv;
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return ms > 0 && tokens > 0 ? tokens / (ms / 1000.0) : null;
    }

    //one prompt read whole, its count and rate. null unless the server says it reused nothing, a cached head would make the read look short and fast
    public static (int Tokens, double TokensPerSecond)? ColdPrompt(string? timings)
    {
        return Prompt(timings) is { Cached: 0, Tokens: > 0, Ms: > 0 } read ? (read.Tokens, read.Tokens / (read.Ms / 1000.0)) : null;
    }

    //null when the timings don't give the prompt's count and its time, both as numbers
    public static PromptRead? Prompt(string? timings)
    {
        if (timings is not { Length: > 0 }) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(timings);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object
                && root.TryGetProperty("prompt_n", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.Number && n.TryGetInt32(out var tokens)
                && root.TryGetProperty("prompt_ms", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Number && d.TryGetDouble(out var ms))
                return new PromptRead(tokens, ms, TryCached(root, out var cached) ? cached : null);
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    //llama-server's count of prompt tokens the slot already held, and a value that is not a number is no count
    internal static bool TryCached(System.Text.Json.JsonElement root, out int cached)
    {
        cached = 0;
        return root.ValueKind == System.Text.Json.JsonValueKind.Object
            && root.TryGetProperty("cache_n", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number
            && c.TryGetInt32(out cached);
    }

    //the count of prompt tokens the slot held for this request, null when the timings say nothing
    public static int? Cached(string? timings)
    {
        if (timings is not { Length: > 0 }) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(timings);
            return TryCached(doc.RootElement, out var cached) ? cached : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    //the tokens a slot read again because it no longer held the previous prompt, null when nothing says so
    public static int? Lost(int previousPromptTokens, string? timings)
    {
        if (timings is not { Length: > 0 }) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(timings);
            return TryCached(doc.RootElement, out var cached) && cached < previousPromptTokens ? previousPromptTokens - cached : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
