namespace Gatto.Core.Memory;

//compose the model-facing index in the prompt from the fact files, capped at the measured ratio, with no aggregate file stored on disk
public static class MemoryIndex
{
    //characters per token measured on the index text of a local tokenizer, lower than the four used for messages because paths and backticks tokenize short
    internal const double CharsPerToken = 3.3;

    //null Text means the caller omits the whole ## Memory block, and TruncatedLines counts the whole lines the budget dropped
    public sealed record LoadResult(string? Text, int TruncatedLines)
    {
        //the facts the index lists, one line each
        public int ShownLines => string.IsNullOrEmpty(Text) ? 0 : Text.AsSpan().Count('\n') + 1;
    }

    //the line that closes a cut index in the prompt, in the words the skills list uses for its own
    public static string LeftOutLine(int n) => n == 1 ? "[1 more fact is not listed here]" : $"[{n} more facts are not listed here]";

    //true for that closing line, which is no fact
    public static bool IsLeftOutLine(string line) =>
        line == LeftOutLine(1) || (line.StartsWith('[') && line.EndsWith(" more facts are not listed here]", StringComparison.Ordinal));

    //what the banner says in passing when the budget left facts out, null when it left none
    public static Aside? Aside(int shown, int leftOut) => leftOut <= 0
        ? null
        : new($"memory index: {shown} of {Plural.Of(shown + leftOut, "fact")} shown", $"memory: {shown} of {Plural.Of(shown + leftOut, "fact")}");

    //whole lines only, so a partial fact never surfaces, and a file whose first line is blank contributes nothing
    public static LoadResult Compose(string projectRoot, int budgetTokens)
    {
        var lines = BuildLines(projectRoot);

        if (lines.Count == 0) return new LoadResult(null, 0);

        var capChars = budgetTokens * CharsPerToken;
        var included = 0;
        var cumulative = 0;
        foreach (var line in lines)
        {
            var cost = line.Length + 1;   //the newline after the line counts toward the cap too
            if (cumulative + cost > capChars) break;
            cumulative += cost;
            included++;
        }

        //an empty slice joins to "" so an over-budget index still shows its truncation note
        return new LoadResult(string.Join('\n', lines.Take(included)), lines.Count - included);
    }

    //the whole index with no cap
    public static string ComposeUncapped(string projectRoot) =>
        string.Join('\n', BuildLines(projectRoot));

    //model-authored facts first and machine-fed c- facts after, since Compose drops from the tail and the harvested facts should go first
    private static List<string> BuildLines(string projectRoot)
    {
        var lines = new List<string>();

        var ordered = MemoryDir.FactFiles(projectRoot)
            .OrderBy(p => Path.GetFileName(p).StartsWith(FactSlug.Prefix, StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(Path.GetFileName, StringComparer.Ordinal);

        foreach (var path in ordered)
        {
            string raw;
            try
            {
                raw = File.ReadAllText(path);
            }
            //skip one unreadable fact (locked, ACL-denied, a directory at the path) without losing the facts beside it
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            var split = raw.Split('\n');
            var first = StripCr(split.Length > 0 ? split[0] : "");
            if (string.IsNullOrWhiteSpace(first)) continue;

            //point at the file only when a line after the first has content, and say how many so a read is a priced turn
            var detail = split.Skip(1).Count(l => !string.IsNullOrWhiteSpace(StripCr(l)));
            lines.Add(detail > 0 ? $"{first} → {Path.GetFileName(path)} (+{Plural.Of(detail, "line")})" : first);
        }

        return lines;
    }

    private static string StripCr(string line) => line.EndsWith('\r') ? line[..^1] : line;
}
