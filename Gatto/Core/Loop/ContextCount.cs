using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Session;

namespace Gatto.Core.Loop;

//the groups /context draws the window in, the first two the prefix: what gatto and the user's files put there, and what extensions added
public enum ContextGroup { Prefix, Extensions, User, Messages, Reasoning, ToolResults }

//one part of a request with the text the server would read for it, the detail drawn after the label behind the glyph set's dot
public sealed record ContextPartText(string Label, ContextGroup Group, string Text, string? Detail = null, int Pictures = 0);

//one part with its count, exact from the server's tokenizer or estimated from its characters
public sealed record ContextPart(string Label, ContextGroup Group, int Tokens, string? Detail = null);

//the last request's prompt split into what the server reused and what it read fresh
public sealed record ContextCache(int FromCache, int Fresh);

//everything /context draws: fell back means an exact count was tried and a server call failed, before first request that nothing was sent yet
public sealed record ContextFigures(
    int? Window, int Total, bool Exact, bool FellBack, bool BeforeFirstRequest, double? AutoCompactAt,
    IReadOnlyList<ContextPart> Parts, ContextCache? Cache,
    string? Folder = null,   //the session's working folder, whole, which the status line shows only by its tail
    IReadOnlyList<int>? OfferedWindows = null);   //the sizes the provider lists for the model, drawn beside the window when another is offered

//what the figures are built from: the composed prefix, the tools by source, the request last sent and the usage the loop measured
public sealed record ContextInputs(
    string Model, string SystemText, IReadOnlyList<ContextPartText> SystemParts,
    IReadOnlyList<ToolSpec> BuiltinTools, IReadOnlyList<(string Extension, ToolSpec Tool)> ExtensionTools,
    RequestShape Shape, int? Window, double? AutoCompactAt, double Ratio, int? LastPromptTokens, string? LastTimings,
    Usage? LastUsage = null,
    IReadOnlyList<int>? OfferedWindows = null,
    BaselineSources? Sources = null,   //what the session's own system message was composed from, which on a replay is not what this launch composed
    IReadOnlyList<ChatMessage>? Loaded = null)   //what waits for the first request of a resume: its turns as the last session's requests cut them, and the resume note
{
    //the messages the figures are of: the last request's, or before one the turns it will carry
    public IReadOnlyList<ChatMessage>? Counted => Shape.LastSent ?? Loaded;
}

public static class ContextCount
{
    //the label of what the template adds around the parts, only the exact path can know it
    public const string TemplateMarkup = "template markup";

    //the label of what a compaction left of the conversation, which the system message carries
    public const string CompactSummary = "compact summary";

    //what stands between two blocks of the system text, which the marks leave out
    public const string BlockGap = "\n\n";

    //a system text split by the marks it was composed with, one part per source in first-seen order, the blocks of a source joined as the prompt joins them. null when there are no marks or the text ends before they do
    public static IReadOnlyList<ContextPartText>? SystemParts(string text, IReadOnlyList<SystemPartMark>? marks)
    {
        if (marks is not { Count: > 0 }) return null;
        var (blocks, at) = (new List<(string Label, string? Detail, string Text)>(), 0);
        foreach (var m in marks)
        {
            if (m.Length < 0 || m.Length > text.Length - at) return null;
            if (m.Label is { } label) blocks.Add((label, m.Detail, text.Substring(at, m.Length)));
            at += m.Length + BlockGap.Length;
        }
        return [.. blocks.GroupBy(b => b.Label).Select(g =>
            new ContextPartText(g.Key, ContextGroup.Prefix, string.Join(BlockGap, g.Select(b => b.Text)), g.First().Detail))];
    }

    //an extension's row by its file name, as /tools names it, so no extension can take the name of a part of gatto's own
    public static string ExtensionLabel(string name) => name + ".csx";

    //exact through the counter when there is one and every call answers, else the estimate. it reads only its inputs, never the live conversation
    public static async Task<ContextFigures> BuildAsync(ContextInputs inputs, ITokenCounter? counter, CancellationToken ct)
    {
        var parts = Parts(inputs);
        var before = inputs.Shape.LastSent is null;
        var cache = Cache(inputs.LastTimings) ?? Cache(inputs.LastUsage);

        if (counter is not null)
        {
            //a template can refuse a request with no user turn, so an empty one stands in for the wrapper the first message will have
            var messages = inputs.Counted ?? [new ChatMessage("system", inputs.SystemText)];
            if (before && messages[^1].Role != "user") messages = [.. messages, new ChatMessage("user", "")];
            var request = new ChatRequest(inputs.Model, messages, inputs.Shape.Tools,
                inputs.Shape.SamplingOverrides, inputs.Shape.BodyOverrides);
            if (await counter.CountInputTokensAsync(request, ct) is int total)
            {
                var counted = new List<ContextPart>();
                foreach (var p in parts)
                {
                    if (p.Text.Length == 0) { counted.Add(new ContextPart(p.Label, p.Group, PicturesTokens(p), p.Detail)); continue; }
                    if (await counter.TokenizeCountAsync(p.Text, ct) is not int n) { counted = null; break; }
                    counted.Add(new ContextPart(p.Label, p.Group, n + PicturesTokens(p), p.Detail));
                }
                if (counted is not null)
                {
                    var markup = Math.Max(0, total - counted.Sum(c => c.Tokens));
                    counted.Insert(PrefixEnd(counted), new ContextPart(TemplateMarkup, ContextGroup.Prefix, markup));
                    return new ContextFigures(inputs.Window, total, true, false, before, inputs.AutoCompactAt, Ranked(counted), cache,
                        OfferedWindows: inputs.OfferedWindows);
                }
            }
        }

        //chars over four and the pictures, scaled by the server's ratio, and the total is the server's own reading when there is one
        var estimated = parts.Select(p => new ContextPart(p.Label, p.Group,
            (int)Math.Round((p.Text.Length / 4.0 + PicturesTokens(p)) * inputs.Ratio), p.Detail)).ToList();
        var sum = estimated.Sum(e => e.Tokens);
        var totalEstimate = before ? sum : inputs.LastPromptTokens ?? sum;
        return new ContextFigures(inputs.Window, totalEstimate, false, counter is not null, before, inputs.AutoCompactAt,
            Ranked(estimated), cache, OfferedWindows: inputs.OfferedWindows);
    }

    //the prefix part by part, then the conversation as last sent by role, reasoning apart and tool results with their count
    internal static List<ContextPartText> Parts(ContextInputs inputs)
    {
        var parts = inputs.SystemParts.ToList();
        parts.Add(new ContextPartText("tools", ContextGroup.Prefix, SpecsJson(inputs.BuiltinTools), $"{inputs.BuiltinTools.Count} built-in"));
        parts.AddRange(Extensions(inputs));
        //read from the messages the figures are of, or from the prompt the first request will lead with
        var system = inputs.Counted is { } counted ? counted.FirstOrDefault(m => m.Role == "system")?.Content : inputs.SystemText;
        if (Compactor.SummaryIn(system) is { } summary) parts.Add(new ContextPartText(CompactSummary, ContextGroup.Messages, summary));
        if (inputs.Counted is not { } sent) return parts;

        var chat = sent.Where(m => m.Role != "system").ToList();
        var tools = chat.Where(m => m.Role == "tool").ToList();
        //a background end is gatto's record, not the user's words, so it counts on its own line
        var ends = chat.Where(m => m.Role == "user" && m.Background is not null).ToList();
        //a tool's image record is gatto's too, counted on its own line with the pictures it carries
        var images = chat.Where(m => m.Role == "user" && m.By == ImageDelivery.By).ToList();
        var continues = chat.Where(m => m.Role == "user" && m.By == ContinueRecord.By).ToList();
        var typed = chat.Where(m => m.Role == "user" && m.Background is null && m.By is null).ToList();
        parts.Add(new ContextPartText("user", ContextGroup.User, Join(typed.Select(Words)), Pictures: typed.Sum(m => m.Images?.Count ?? 0)));
        //what a resume told the model rides the user's record and is not the user's words either, and what an extension added in it is on that extension's row
        var notes = Notes(sent);
        if (notes.Count > 0)
            parts.Add(new ContextPartText("resume notes", ContextGroup.Messages, Join(notes.Select(n => n.Others)), $"{notes.Count}"));
        if (ends.Count > 0)
            parts.Add(new ContextPartText("background", ContextGroup.Messages, Join(ends.Select(m => m.Content)), $"{ends.Count}"));
        if (images.Count > 0)
        {
            var pictures = images.Sum(m => m.Images?.Count ?? 0);
            parts.Add(new ContextPartText("images", ContextGroup.Messages, Join(images.Select(m => m.Content)), $"{pictures}", pictures));
        }
        if (continues.Count > 0)
            parts.Add(new ContextPartText("continues", ContextGroup.Messages, Join(continues.Select(m => m.Content)), $"{continues.Count}"));
        parts.Add(new ContextPartText("assistant", ContextGroup.Messages, Join(chat.Where(m => m.Role == "assistant")
            .SelectMany(m => new[] { m.Content }.Concat(m.ToolCalls?.Select(c => c.Name + c.ArgumentsJson) ?? [])))));
        parts.Add(new ContextPartText("reasoning", ContextGroup.Reasoning, Join(chat.Select(m => m.ReasoningContent))));
        parts.Add(new ContextPartText("tool results", ContextGroup.ToolResults, Join(tools.Select(m => m.Content)), $"{tools.Count}"));
        return parts;
    }

    //the typed text of a user record, the note a resume put ahead of it left out
    private static string? Words(ChatMessage m) =>
        m.Update is { } u && m.Content?.StartsWith(u.Text, StringComparison.Ordinal) == true ? m.Content[u.Text.Length..] : m.Content;

    private static List<(IReadOnlyList<(string Extension, string Text)> Added, string Others)> Notes(IReadOnlyList<ChatMessage>? sent) =>
        [.. (sent ?? []).Where(m => m.Update is not null).Select(m => ResumeUpdate.Split(m.Update!))];

    //one part for each extension, its policy line, its text and its tools together. the first two are read from the session's own sources and its resume notes, so what the model still holds keeps its row when its extension failed or is gone
    private static IEnumerable<ContextPartText> Extensions(ContextInputs inputs) =>
        (inputs.Sources?.Policy ?? []).Select(p => (p.Extension, Text: p.Line))
            .Concat((inputs.Sources?.Blocks ?? []).Select(b => (b.Extension, b.Text)))
            .Concat(Notes(inputs.Counted).SelectMany(n => n.Added))
            .Concat(inputs.ExtensionTools.GroupBy(t => t.Extension, StringComparer.Ordinal)
                .Select(g => (Extension: g.Key, Text: SpecsJson([.. g.Select(t => t.Tool)]))))
            .GroupBy(p => p.Extension, StringComparer.Ordinal)
            .Select(g => new ContextPartText(ExtensionLabel(g.Key), ContextGroup.Extensions, Join(g.Select(p => p.Text))));

    //the extensions largest first, since the one that takes the most is the one looked for, and every other part keeps its place
    private static List<ContextPart> Ranked(List<ContextPart> parts)
    {
        var at = parts.FindIndex(p => p.Group == ContextGroup.Extensions);
        if (at < 0) return parts;
        var ranked = parts.Where(p => p.Group == ContextGroup.Extensions)
            .OrderByDescending(p => p.Tokens).ThenBy(p => p.Label, StringComparer.Ordinal).ToList();
        return [.. parts.Take(at), .. ranked, .. parts.Skip(at + ranked.Count)];
    }

    //a picture has no text to tokenize, so its row carries the per-picture estimate on top of its line
    private static int PicturesTokens(ContextPartText p) => p.Pictures * ContextBudget.ImageTokensEstimate;

    private static int PrefixEnd(List<ContextPart> parts)
    {
        var i = parts.FindIndex(p => p.Group != ContextGroup.Prefix);
        return i < 0 ? parts.Count : i;
    }

    private static string Join(IEnumerable<string?> texts) => string.Join("\n", texts.Where(t => !string.IsNullOrEmpty(t)));

    private static string SpecsJson(IReadOnlyList<ToolSpec> specs) =>
        specs.Count == 0 ? "" : JsonSerializer.Serialize(specs.Select(s => new { s.Name, s.Description, Parameters = s.ParametersSchema }));

    //a cloud server's usage names the cached part of the prompt, and the rest of the prompt was read fresh
    private static ContextCache? Cache(Usage? usage) =>
        usage is { CachedTokens: int cached } ? new ContextCache(cached, Math.Max(0, usage.PromptTokens - cached)) : null;

    //llama-server's timings carry cache_n and prompt_n, a server that reports neither gets no cache line
    private static ContextCache? Cache(string? timings)
    {
        if (timings is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(timings);
            var root = doc.RootElement;
            return ServerTimings.TryCached(root, out var cached)
                && root.TryGetProperty("prompt_n", out var p) && p.TryGetInt32(out var fresh)
                ? new ContextCache(cached, fresh) : null;
        }
        catch (JsonException) { return null; }
    }
}
