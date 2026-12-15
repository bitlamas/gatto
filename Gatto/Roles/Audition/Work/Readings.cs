using System.Text.Json;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

//calls that came round again in the same order: how many calls make the round, how many whole rounds stood, and how many such runs the turn held
internal sealed record CallCycle(int Period, int Turns, int Runs);

//text that ends in one block over and over: the block's length and how many characters it covers, the last copy cut or not
internal sealed record TextRepeat(int Unit, int Span)
{
    public double Times => Math.Round((double)Span / Unit, 1, MidpointRounding.AwayFromZero);
}

//the arguments of one tool call, a call that never closed included
internal sealed record CallRepeat(string Tool, TextRepeat Arguments);

//what was seen in a turn that no check asks about, at most one of each kind
internal sealed record TurnReadings(CallCycle? Cycle = null, TextRepeat? Reasoning = null, TextRepeat? Answer = null, CallRepeat? Call = null);

//reported and never a cut. what was seen is said, and no cause
internal static class Readings
{
    internal const int LongestPeriod = 6;
    internal const int WholeRounds = 3;

    //held against texts of measured runs, where they found each one that ran on and no other
    internal const int WholeRepeats = 3;
    internal const int RepeatedCharacters = 2_000;

    //names and argument values, whatever the order of the keys or the spacing. arguments that are no JSON are compared as they stand
    public static bool Same(ToolCall a, ToolCall b) => Same(Parsed(a), Parsed(b));

    private static (string Name, string Text, JsonElement? Value) Parsed(ToolCall call)
    {
        try
        {
            using var parsed = JsonDocument.Parse(call.ArgumentsJson);
            return (call.Name, call.ArgumentsJson, parsed.RootElement.Clone());
        }
        catch (JsonException) { return (call.Name, call.ArgumentsJson, null); }
    }

    private static bool Same((string Name, string Text, JsonElement? Value) a, (string Name, string Text, JsonElement? Value) b) =>
        a.Name == b.Name && (a.Text == b.Text || (a.Value is { } x && b.Value is { } y && JsonElement.DeepEquals(x, y)));

    //calls in their order, whichever records held them. runs are found from the first call on and none overlap
    public static CallCycle? Cycle(IEnumerable<ToolCall> calls)
    {
        var all = calls.Select(Parsed).ToArray();
        (int Period, int Length) longest = default;
        var runs = 0;
        for (var at = 0; at < all.Length;)
        {
            var run = Enumerable.Range(1, LongestPeriod).Select(period => (Period: period, Length: RunFrom(at, period))).FirstOrDefault(r => r.Length >= WholeRounds * r.Period);
            if (run.Length == 0)
            {
                at++;
                continue;
            }
            runs++;
            if (run.Length > longest.Length) longest = run;
            at += run.Length;
        }
        return runs == 0 ? null : new CallCycle(longest.Period, longest.Length / longest.Period, runs);

        int RunFrom(int start, int period)
        {
            var end = Math.Min(start + period, all.Length);
            while (end < all.Length && Same(all[end], all[end - period])) end++;
            return end - start;
        }
    }

    //the shortest block the text's end repeats, each character equal to the one a block before it
    public static TextRepeat? RepeatAtEnd(string text)
    {
        if (text.Length < RepeatedCharacters) return null;

        //how far the text read backward matches itself from each place on, every character compared once or twice
        var match = new int[text.Length];
        var (left, right) = (0, 0);
        for (var unit = 1; unit < text.Length; unit++)
        {
            var known = unit < right ? Math.Min(right - unit, match[unit - left]) : 0;
            while (unit + known < text.Length && text[^(known + 1)] == text[^(unit + known + 1)]) known++;
            match[unit] = known;
            if (unit + known > right) (left, right) = (unit, unit + known);

            var span = unit + known;
            if (span >= RepeatedCharacters && span >= (long)WholeRepeats * unit) return new TextRepeat(unit, span);
        }
        return null;
    }

    //the sentences the page shows, one for each thing seen
    public static IEnumerable<string> Words(TurnReadings? seen)
    {
        if (seen?.Cycle is { } c)
            yield return $"the same {(c.Period == 1 ? "call" : $"{c.Period} calls")}, {c.Turns} times in a row{(c.Runs == 1 ? "" : $", the longest of {c.Runs} such runs")}";
        if (seen?.Reasoning is { } r) yield return Repeated("reasoning", r);
        if (seen?.Answer is { } a) yield return Repeated("answer", a);
        if (seen?.Call is { } t) yield return Repeated($"arguments of a {t.Tool} call", t.Arguments);
    }

    private static string Repeated(string text, TextRepeat repeat) =>
        $"the {text} ended in one block of {WorkWords.Number(repeat.Unit)} {(repeat.Unit == 1 ? "character" : "characters")}, {WorkWords.Number(repeat.Times)} times in a row";
}
