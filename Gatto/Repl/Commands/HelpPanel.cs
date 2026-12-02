using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//the help panel's rows, pure in their arguments so a test reads every tab with no loop
internal static class HelpPanel
{
    internal const string WildGloss = "wild mode on or off";
    private const int ColumnGap = 2;

    //a command row is the name and args as the table prints them, its gloss, and a registered row's file dim after it
    public static List<SelectOption> Commands(IReadOnlyList<SlashCommands.Cmd> known) =>
        [.. known.Select(c => new SelectOption(SlashCommands.Left(c), Description: c.Summary, Key: c.Name,
            Trail: c.Source is { } file ? [new SelectRun(file, Theme.Dim)] : null))];

    //the keys and their glosses, the wild toggle fourth since a user reaches for it before a key they discover. a key row is never wrapped
    public static List<DetailRow> Shortcuts(GlyphSet g)
    {
        List<(string Keys, string What)> rows = [.. global::Gatto.Repl.Shortcuts.AllOf(g).Select(s => (s.Keys, s.What))];
        rows.Insert(Math.Min(3, rows.Count), (WildKeys.KeyName, WildGloss));
        var col = rows.Max(r => UnicodeWidth.Of(r.Keys)) + ColumnGap;
        return [.. rows.Select(r => new DetailRow(r.Keys + new string(' ', col - UnicodeWidth.Of(r.Keys)) + r.What))];
    }
}
