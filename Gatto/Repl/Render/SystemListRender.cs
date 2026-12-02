using Gatto.Core;
using Gatto.Terminal;

namespace Gatto.Repl.Render;

//an entry of a list gatto answers: ticked or not, its name, a note ahead of its text and the text
public sealed record SystemListRow(bool Ticked, string Name, string Note, string Text);

//a list under its heading, and the noun its footer counts
public sealed record SystemList(IReadOnlyList<SystemListRow> Rows, string Unit)
{
    //every row as text for a surface that never folds, the tick in its own two cells, cut at the width when there is one
    public IReadOnlyList<string> PlainRows(GlyphSet g, int width) =>
        [.. SystemListRender.Pieces(this, g).Select(ps => SystemListRender.Cut(ps, width, g, (s, _) => s).TrimEnd())];
}

//row indices count from the item's own first row, the blank above it left out
public sealed record SystemListLayout(IReadOnlyList<RenderedRow> Rows, int HeadRows, int Shown, int FooterRow, int ActionStart, int ActionEnd, ShellAction Action);

//a list in columns under an answer's hang, five rows of it and a footer that counts what it hides, or every row
public static class SystemListRender
{
    public const int Height = ToolWindow.Height;

    internal enum Ink { None, Tick, Name, Installed, Dim }

    public static bool Folds(SystemList list) => list.Rows.Count > Height;

    public static int MaxTop(SystemList list) => Math.Max(0, list.Rows.Count - Height);

    public static SystemListLayout Layout(IReadOnlyList<RenderedRow> head, SystemList list, bool folded, int top, int width, Theme theme, GlyphSet g)
    {
        var rows = new List<RenderedRow>(head);
        var all = Pieces(list, g);
        var window = folded && Folds(list);
        var first = window ? Math.Clamp(top, 0, MaxTop(list)) : 0;
        var shown = window ? Height : all.Count;
        string Paint(string s, Ink ink) => ink switch
        {
            Ink.Tick => theme.Paint(s, Theme.Ok),
            Ink.Installed => theme.Paint(s, Theme.Bright, bold: true),
            Ink.Dim => theme.Paint(s, Theme.Dim),
            _ => s,
        };
        for (var i = first; i < first + shown; i++)
            rows.Add(new(width is > 0 and <= 2 ? "" : GutterWrap.Hang + Cut(all[i], width > 0 ? width - GutterWrap.Hang.Length : 0, g, Paint), false, 0, ItemRender.AnswerHang.Length));
        if (!Folds(list)) return new(rows, head.Count, shown, -1, 0, 0, ShellAction.None);

        var below = all.Count - first - shown;
        List<(string Text, bool Action)> parts = window
            ? [($"{g.Up} {first} above {g.Dot} ", false), ($"{g.Ellipsis} {below} more {g.Dot} ", false), ("show all", true)]
            : [("show less", true), ($" {g.Dot} {Plural.Of(all.Count, list.Unit)}", false)];
        if (window && below == 0) parts.RemoveAt(1);
        if (window && first == 0) parts.RemoveAt(0);
        //a footer wider than the window drops its counts, so the action keeps its words
        while (width > 0 && parts.Count > 1 && ItemRender.AnswerHang.Length + parts.Sum(p => UnicodeWidth.Of(p.Text)) > width)
            parts.RemoveAt(parts[0].Action ? 1 : 0);
        var col = ItemRender.AnswerHang.Length;
        var painted = ItemRender.AnswerHang;
        int start = 0, end = 0;
        foreach (var (text, action) in parts)
        {
            if (action) (start, end) = (col, col + UnicodeWidth.Of(text));
            painted += theme.Paint(text, action ? Theme.Thought : Theme.Dim);
            col += UnicodeWidth.Of(text);
        }
        rows.Add(new(width > 0 ? TermText.TruncateCells(painted, width, g) : painted, false, 0, ItemRender.AnswerHang.Length));
        if (width > 0) (start, end) = (Math.Min(start, width), Math.Min(end, width));
        return new(rows, head.Count, shown, rows.Count - 1, start, end, window ? ShellAction.ShowAll : ShellAction.ShowLess);
    }

    //each row in pieces, the name column measured over the whole list so nothing moves when it opens. a note takes room on its own row alone
    internal static IReadOnlyList<IReadOnlyList<(string Text, Ink Ink)>> Pieces(SystemList list, GlyphSet g)
    {
        var clean = list.Rows.Select(r => r with { Name = TermText.Sanitize(r.Name), Note = TermText.Sanitize(r.Note), Text = TermText.Sanitize(r.Text) }).ToList();
        var name = clean.Max(r => (int?)UnicodeWidth.Of(r.Name)) ?? 0;
        static string Fill(string s, int cells) => new(' ', cells - UnicodeWidth.Of(s) + 2);
        return [.. clean.Select(r => (IReadOnlyList<(string, Ink)>)
        [
            r.Ticked ? (g.Ok, Ink.Tick) : (new string(' ', UnicodeWidth.Of(g.Ok)), Ink.None), (" ", Ink.None),
            (r.Name, r.Ticked ? Ink.Installed : Ink.Name), (Fill(r.Name, name), Ink.None),
            (string.Join($" {g.Dot} ", new[] { r.Note, r.Text }.Where(s => s.Length > 0)), Ink.Dim),
        ])];
    }

    //the pieces on one row, each piece past the edge cut with the mark and the ones after it dropped
    internal static string Cut(IReadOnlyList<(string Text, Ink Ink)> pieces, int width, GlyphSet g, Func<string, Ink, string> paint)
    {
        var last = pieces.Count - 1;
        while (last >= 0 && pieces[last].Text.Trim().Length == 0) last--;
        var row = "";
        var left = width > 0 ? width : int.MaxValue;
        for (var i = 0; i <= last && left > 0; i++)
        {
            var text = UnicodeWidth.Of(pieces[i].Text) <= left ? pieces[i].Text : TermText.TruncateCells(pieces[i].Text, left, g);
            if (text.Length > 0) row += paint(text, pieces[i].Ink);
            if (text.Length != pieces[i].Text.Length) break;
            left -= UnicodeWidth.Of(text);
        }
        return row;
    }
}
