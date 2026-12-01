using Gatto.Core.Client;
using Gatto.Core.Session;

namespace Gatto.Core.Loop;

//the All policy resends every reasoning block and None strips them, both decide the same way on every turn so the prefix cache holds
public enum ReasoningHistory { All, None }

//shape a copy of the request, the conversation and the session file keep the full tool results
public static class ContextBudget
{
    //the one place the window fractions live, elide at or above 90% and still over is past 100%
    private const double ElideAtFraction = 0.90;

    //a cut goes down to 60% of the window, so 30% of growth passes before the prefix moves again, where cutting to just under 90% moved it on most rounds
    private const double ElideDownToFraction = 0.60;

    //chars over four for message text, which stays at four while the memory index uses its own measured ratio
    private const int CharsPerToken = 4;

    //the newest three rounds are safe from elision. this window is for elision only, a per-turn use would slide the prefix every turn
    public const int RecentRounds = 3;

    //a result below this many chars isn't worth eliding, each elision invalidates the KV prefix from there on
    private const int MinElidableChars = 200;

    //everything before this index is old enough to elide, and it never moves backwards, a retreat would un-elide a result and re-prefill
    public static int ElideBefore(IReadOnlyList<int> roundStarts, int turnUserIndex) =>
        roundStarts.Count > RecentRounds ? roundStarts[^RecentRounds] : turnUserIndex;

    //one picture's tokens, an estimate read on one vision model, since a picture has no characters to count
    public const int ImageTokensEstimate = 1950;

    //counts what the given messages hold, callers that want the size of the real request must estimate the shaped copy
    public static int Estimate(IEnumerable<ChatMessage> messages)
    {
        long chars = 0;
        long images = 0;
        foreach (var m in messages)
        {
            chars += m.Content?.Length ?? 0;
            chars += m.ReasoningContent?.Length ?? 0;
            images += m.Images?.Count ?? 0;
            if (m.ToolCalls is { } calls)
                foreach (var c in calls)
                    chars += c.ArgumentsJson?.Length ?? 0;
        }
        return (int)(chars / CharsPerToken + images * ImageTokensEstimate);
    }

    //the json each tool definition adds around its name, description and schema, an approximation of the request body
    internal const int ToolEnvelopeChars = 60;

    //the tool definitions every request carries, by the same chars/4 rule. left out, the measured ratio reads this fixed cost as message density
    public static int EstimateTools(IReadOnlyList<ToolSpec> tools)
    {
        long chars = 0;
        foreach (var t in tools)
            chars += t.Name.Length + t.Description.Length + t.ParametersSchema.GetRawText().Length + ToolEnvelopeChars;
        return (int)(chars / CharsPerToken);
    }

    //estimated tokens added since the last server reading, scaled by the growth ratio, and 0 when there is no reading yet
    public static int GrowthSinceLastRequest(Conversation convo, ContextUsageState usage) =>
        GrowthSinceLastRequest(convo.Messages, usage);

    //the same figure over a list, which a reader off the turn's thread passes as a copy
    public static int GrowthSinceLastRequest(IReadOnlyList<ChatMessage> messages, ContextUsageState usage) =>
        usage.LastMessageCount is int from && from < messages.Count
            ? (int)(Estimate(messages.Skip(from)) * usage.GrowthRatio)
            : 0;

    //one source for the context figure, server truth plus what has been appended since, and never strip the growth term
    public static int? UsedTokens(Conversation convo, ContextUsageState? usage) => UsedTokens(convo.Messages, usage);

    public static int? UsedTokens(IReadOnlyList<ChatMessage> messages, ContextUsageState? usage) =>
        usage?.LastPromptTokens is int lastPrompt
            ? lastPrompt + GrowthSinceLastRequest(messages, usage)
            : null;

    //the request copy only, a record with an update goes out as the update, a blank line, then the typed text
    public static IReadOnlyList<ChatMessage> ShapeUpdates(IReadOnlyList<ChatMessage> messages)
    {
        ChatMessage[]? working = null;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Update is not { } u) continue;
            working ??= messages.ToArray();
            working[i] = working[i] with { Content = u.Text + "\n\n" + (working[i].Content ?? "") };
        }
        return working ?? messages;
    }

    //the request copy only, and no policy may decide a message from what comes after it, that slides the boundary and re-prefills
    public static IReadOnlyList<ChatMessage> ShapeReasoning(
        IReadOnlyList<ChatMessage> messages, ReasoningHistory policy)
    {
        if (policy == ReasoningHistory.All) return messages;

        ChatMessage[]? working = null;
        for (var i = 0; i < messages.Count; i++)
        {
            //a record can hold reasoning items with no summary text, so the items are visited on their own
            if (messages[i].ReasoningContent is not { Length: > 0 } && messages[i].OutputItems is null) continue;
            working ??= messages.ToArray();
            working[i] = working[i] with { ReasoningContent = null, OutputItems = OutputItems.WithoutReasoning(working[i].OutputItems) };
        }
        return working ?? messages;
    }

    //elides the oldest results past 90% down to 60%, never from protectFromIndex, always up to elidedThrough, and only that when extend is false. a count given decides in place of the ratio
    public static (IReadOnlyList<ChatMessage> Messages, int ElidedCount, bool StillOver, int ElidedThrough) Apply(
        IReadOnlyList<ChatMessage> messages, int? budgetTokens, int protectFromIndex, double ratio = 1.0, int elidedThrough = 0,
        int overheadTokens = 0, bool extend = true, int? countTokens = null, double growthRatio = 1.0)
    {
        if (budgetTokens is not int budget || budget <= 0)
            return (messages, 0, false, elidedThrough);

        var saved = 0.0;   //what the cuts of this call took off the count, the re-cuts below the frontier never add to it
        double Counted(IReadOnlyList<ChatMessage> m) => countTokens is int count ? count - saved : Counts(m, overheadTokens, ratio);
        var elideAt = budget * ElideAtFraction;
        if (elidedThrough <= 0 && (!extend || Counted(messages) < elideAt))
            return (messages, 0, Counted(messages) > budget, 0);   //nothing trimmed before and nothing to start, so the request goes whole

        //a fresh array, records are immutable so the caller's list is never mutated, this stays the request copy only
        var working = messages.ToArray();
        var elided = 0;
        var through = elidedThrough;
        var limit = Math.Min(protectFromIndex, working.Length);

        void CutAt(int i)
        {
            var content = working[i].Content ?? "";
            //a tool's pictures go and its line stays, and neither size guard below applies
            if (working[i] is { By: not null, Images.Count: > 0 } read)
            {
                working[i] = read with { Images = null, Content = content + " — images elided, read_file reads them again" };
                elided++;
                through = Math.Max(through, i + 1);
                return;
            }
            string stub;
            if (working[i].Role == "tool") stub = Cut(content, ToolNameFor(working, i) + " result", " — re-run if needed");
            //a background end's head line already says what ran and how it ended, so it is the stub's subject and no head is kept
            else if (working[i].Background is not null) stub = Marker(content.Length, Tools.BackgroundTasks.HeadOf(content), " — output elided");
            else return;
            var originalChars = content.Length;
            //skip a result that isn't longer than its stub or below MinElidableChars, eliding either would grow the request or rewrite the prefix for nothing
            if (originalChars <= stub.Length || originalChars < MinElidableChars) return;
            working[i] = working[i] with { Content = stub };
            elided++;
            through = Math.Max(through, i + 1);
        }

        //what an earlier request cut is cut again, so the prefix the server holds stays the same
        for (var i = 0; i < limit && i < elidedThrough; i++) CutAt(i);

        //a cut that starts goes down to the lower line in one step, so the frontier and the prefix move rarely
        if (extend && Counted(working) >= elideAt)
        {
            var target = budget * ElideDownToFraction;
            for (var i = elidedThrough; i < limit && Counted(working) >= target; i++)
            {
                var before = working[i];
                CutAt(i);
                if (countTokens is not null) saved += Saving(before, working[i], growthRatio);
            }
        }

        var stillOver = Counted(working) > budget;   //compared with the full budget, above the 90% elision threshold
        return (elided == 0 ? messages : working, elided, stillOver, through);
    }

    //what one cut takes off the server's count: its text by the growth ratio, its pictures by the constant. a tool's picture record grows its line, so the text part can be negative
    internal static double Saving(ChatMessage before, ChatMessage after, double growthRatio)
    {
        if (ReferenceEquals(before, after)) return 0;
        var chars = (before.Content?.Length ?? 0) - (after.Content?.Length ?? 0);
        var images = (before.Images?.Count ?? 0) - (after.Images?.Count ?? 0);
        return (double)chars / CharsPerToken * growthRatio + images * ImageTokensEstimate;
    }

    //what a request of these messages costs the server, the fixed tool definitions included, in the server's tokens
    public static double Counts(IReadOnlyList<ChatMessage> messages, int overheadTokens, double ratio) =>
        (Estimate(messages) + overheadTokens) * ratio;

    //a result this long keeps its head when cut, a shorter one becomes a bare stub since its head would cost about what the cut saves
    internal const int HeadKeepChars = 300;
    internal const int HeadFromChars = 4 * HeadKeepChars;

    //the stub for a cut result, with its head above the marker when the result is long, so the first line of a file is never lost
    internal static string Cut(string content, string what, string after)
    {
        if (content.Length < HeadFromChars) return Marker(content.Length, what, after);
        var head = Head(content);
        return head + "\n" + $"[elided: {what}, {content.Length} chars, the first {head.Length} shown above{after}]";
    }

    //the bare marker a cut leaves, with nothing of the content kept above it
    internal static string Marker(int chars, string what, string after) => $"[elided: {what}, {chars} chars{after}]";

    //the first HeadKeepChars of a result, ending on a whole line when one fits
    private static string Head(string content)
    {
        var nl = content.LastIndexOf('\n', HeadKeepChars - 1);
        return nl > 0 ? content[..nl].TrimEnd('\r') : content[..Tools.ToolArgs.SafeCut(content, HeadKeepChars)];
    }

    //looks back for the assistant call with this id, and falls back to the literal tool
    private static string ToolNameFor(IReadOnlyList<ChatMessage> messages, int toolIndex)
    {
        var id = messages[toolIndex].ToolCallId;
        if (id is null) return "tool";
        for (var j = toolIndex - 1; j >= 0; j--)
        {
            if (messages[j].ToolCalls is not { } calls) continue;
            foreach (var c in calls)
                if (c.Id == id) return c.Name;
        }
        return "tool";
    }
}
