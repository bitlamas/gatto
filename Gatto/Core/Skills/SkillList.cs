using Gatto.Core.Memory;

namespace Gatto.Core.Skills;

//one row of the list the model is told, its description already cut
public sealed record SkillRow(string Name, string Description, string Path);

//the block of the prompt that names the skills, oldest first so a new skill is a new last row and nothing before it moves
public static class SkillList
{
    public const int DescriptionCap = 300;

    public const string Heading =
        "## Skills (instruction files on this machine. when one fits the task, read it with read_file and follow it; otherwise leave them):";

    //creation order then name, each description cut, and the rows that fit the budget kept oldest first, so the newest are the ones left out
    public static (IReadOnlyList<SkillRow> Rows, int LeftOut) Cut(IReadOnlyList<Skill> skills, int budgetTokens)
    {
        var ordered = skills
            .OrderBy(s => s.CreatedUtc)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new SkillRow(s.Name, Shortened(s.Description), s.Path))
            .ToList();
        var capChars = budgetTokens * MemoryIndex.CharsPerToken;
        //the most rows whose block, with its left-out line when one is needed, fits
        var fits = 0;
        var used = Heading.Length;
        for (var k = 1; k <= ordered.Count; k++)
        {
            used += RowText(ordered[k - 1]).Length + 1;
            var tail = k < ordered.Count ? LeftOutLine(ordered.Count - k).Length + 1 : 0;
            if (used + tail <= capChars) fits = k;
        }
        return (ordered.Take(fits).ToList(), ordered.Count - fits);
    }

    //null with no row, so a seat with no skill carries no heading
    public static string? Block(IReadOnlyList<SkillRow> rows, int leftOut)
    {
        if (rows.Count == 0) return null;
        var lines = new List<string> { Heading };
        lines.AddRange(rows.Select(RowText));
        if (leftOut > 0) lines.Add(LeftOutLine(leftOut));
        return string.Join("\n", lines);
    }

    //the path has its own line, so a description that holds brackets or colons cannot blur where the path starts
    public static string RowText(SkillRow row) => $"- {row.Name}: {row.Description}\n  {row.Path}";

    private static string LeftOutLine(int n) => n == 1 ? "[1 more skill is not listed here]" : $"[{n} more skills are not listed here]";

    private static string Shortened(string description) =>
        description.Length > DescriptionCap ? description[..DescriptionCap] + "..." : description;
}
