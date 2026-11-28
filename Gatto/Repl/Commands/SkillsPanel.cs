using Gatto.Core.Skills;
using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//the /skills panel's rows and detail, pure in the held set and the rows the last composition took, so a test reads them without a session
internal static class SkillsPanel
{
    public const string Empty = "no skills found";
    public const string Listed = "listed";
    public const string OverBudget = "not listed, over the budget";
    public const string ListOff = "not listed, the list is off";
    public const string NoSeat = "not listed, this seat gets no list";

    //where a folder sits, with claude before it for the other harness's
    public static string PlaceWord(SkillPlace place) => place switch
    {
        SkillPlace.Home => "home",
        SkillPlace.Project => "project",
        SkillPlace.Parent => "parent",
        SkillPlace.ClaudeHome => "claude home",
        SkillPlace.ClaudeProject => "claude project",
        _ => "claude parent",
    };

    //the skills in the order the list gives them, then each folder that is not one with its reason
    public static IReadOnlyList<Skill> Ordered(SkillSet set) =>
        [.. set.Skills.OrderBy(s => s.CreatedUtc).ThenBy(s => s.Name, StringComparer.Ordinal)];

    //what the row of a skill a command's name took says in place of its description
    public static string NotInvoked(string name) => $"not invoked by /{name}, which is the command";

    //a skill whose name a command took says so in place of its description
    public static string RowText(Skill skill, Func<Skill, bool> invocable) => invocable(skill) ? skill.Description : NotInvoked(skill.Name);

    public static IReadOnlyList<SelectOption> Rows(SkillSet set, Func<Skill, bool> invocable) =>
    [
        .. Ordered(set).Select(s => new SelectOption(s.Name, Description: TermText.Sanitize(RowText(s, invocable)), Key: s.Path,
            Trail: [new SelectRun(PlaceWord(s.Place), Theme.Dim)])),
        .. set.NotSkills.Select(n => new SelectOption(TermText.Sanitize(Path.GetFileName(n.Folder)), Description: TermText.Sanitize(n.Reason), Key: n.Folder,
            Trail: [new SelectRun(PlaceWord(n.Place), Theme.Dim)])),
    ];

    //read from what was composed: a row of the last list, the list turned off, a seat that took none while skills are held, else the budget left it out
    public static string Label(Skill skill, IReadOnlyList<SkillRow> listed, bool listOn)
    {
        if (listed.Any(r => string.Equals(r.Path, skill.Path, StringComparison.OrdinalIgnoreCase))) return Listed;
        if (!listOn) return ListOff;
        return listed.Count == 0 ? NoSeat : OverBudget;
    }

    //the path, the body's size, the keys read and not acted on, and whether the model was told of it
    public static IReadOnlyList<DetailRow> Detail(Skill skill, IReadOnlyList<SkillRow> listed, bool listOn, GlyphSet glyphs)
    {
        var rows = new List<DetailRow>
        {
            new(skill.Path, Wrap: true),
            new(BodySize(skill, glyphs)),
        };
        if (skill.OtherKeys.Count > 0) rows.Add(new DetailRow("read and not acted on: " + string.Join(", ", skill.OtherKeys), Wrap: true));
        rows.Add(new DetailRow(Label(skill, listed, listOn), Dim: true));
        return rows;
    }

    public static IReadOnlyList<DetailRow> Detail(NotSkill notSkill) => [new(notSkill.Folder, Wrap: true), new(notSkill.Reason, Dim: true)];

    //what running the skill puts in the context, its body as one message
    private static string BodySize(Skill skill, GlyphSet glyphs) =>
        $"body {glyphs.Approx}{(int)Math.Ceiling(skill.Body.Length / Gatto.Core.Memory.MemoryIndex.CharsPerToken)} tokens";

    //the dim row under the list for a skill Enter composes, whose detail has no key. the size leads, so a narrow panel cuts the file and not the cost
    public static string Under(Skill skill, IReadOnlyList<SkillRow> listed, bool listOn, GlyphSet glyphs)
    {
        var parts = new List<string> { BodySize(skill, glyphs), Label(skill, listed, listOn), skill.Path };
        if (skill.OtherKeys.Count > 0) parts.Add("not acted on: " + string.Join(", ", skill.OtherKeys));
        return TermText.Sanitize(string.Join($" {glyphs.Dot} ", parts));
    }

    //the plain face's listing, one line per row, the detail's label after a skill's place
    public static IReadOnlyList<string> Lines(SkillSet set, IReadOnlyList<SkillRow> listed, bool listOn, Func<Skill, bool> invocable)
    {
        if (set.Skills.Count == 0 && set.NotSkills.Count == 0) return [Empty];
        var lines = new List<string>();
        foreach (var s in Ordered(set))
            lines.Add($"  {s.Name}  {RowText(s, invocable)}  ({PlaceWord(s.Place)}, {Label(s, listed, listOn)})");
        foreach (var n in set.NotSkills)
            lines.Add($"  {Path.GetFileName(n.Folder)}  {n.Reason}  ({PlaceWord(n.Place)})");
        return lines;
    }
}
