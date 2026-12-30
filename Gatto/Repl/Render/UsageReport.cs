using System.Globalization;
using Gatto.Core.Client;
using Gatto.Repl.Input;
using Gatto.Terminal;

namespace Gatto.Repl.Render;

//the /usage block: a header, when the numbers were taken, one row a limit with its bar, and the cost
public static class UsageReport
{
    internal const int BarCells = 40;
    internal const int BarFloor = 10;
    internal const int LabelCap = 24;
    private const int Gap = 3;

    internal const string NothingRead = "nothing read yet";
    internal const string NoAllowance = "reports no allowance";

    //the rows as the transcript takes them, the two-cell margin off each so the transcript's own hang stands in for it
    public static IReadOnlyList<string> Unhung(UsageFigures f, int width, Theme theme, GlyphSet g) =>
        [.. Rows(f, width, theme, g).Select(r => r.Rendered.StartsWith("  ", StringComparison.Ordinal) ? r.Rendered[2..] : r.Rendered)];

    public static IReadOnlyList<ContextReport.Row> Rows(UsageFigures f, int width, Theme theme, GlyphSet g)
    {
        var rows = new List<ContextReport.Row>();
        var sep = " " + g.Dot + " ";

        var head = new ReportLine().Add("usage", theme, Theme.Bright, bold: true);
        //a text can clean to nothing, and then it brings no separator
        foreach (var part in f.Rows.Where(a => a.Shape == AllowanceShape.Label).Select(a => a.Label).Prepend(f.Endpoint).Select(t => TermText.Field(t, width, g)).Where(t => t.Length > 0))
            head.Add(sep, theme, Theme.Dim).Add(part, theme, null);
        rows.Add(head.Indent(2));

        if (Source(f) is { } source) rows.Add(new ReportLine().Add(source, theme, Theme.Dim).Indent(2));
        if (f.LastFailure is { } failure)
            rows.Add(new ReportLine().Add("last read failed" + (TermText.Field(failure, width, g) is { Length: > 0 } why ? ": " + why : ""), theme, Theme.Warn).Indent(2));

        var numbered = f.Rows.Where(a => a.Shape != AllowanceShape.Label).ToList();
        if (numbered.Count > 0)
        {
            rows.Add(new ContextReport.Row("", ""));
            rows.AddRange(Table(numbered, width, theme, g));
        }

        if (f.Cost is { } cost)
        {
            rows.Add(new ContextReport.Row("", ""));
            rows.Add(new ReportLine().Add("cost", theme, Theme.Bright, bold: true)
                .Add("  $" + cost.ToString("0.00", CultureInfo.InvariantCulture), theme, Theme.Bright)
                .Add(" accounted by the provider", theme, null).Indent(2));
        }

        //a narrow window cuts a row rather than wrapping it, as the context block does
        return [.. rows.Select(r => UnicodeWidth.Of(r.Visible) <= width ? r
            : new ContextReport.Row(TermText.TruncateCells(r.Rendered, width, g), TermText.TruncateCells(r.Visible, width, g)))];
    }

    //one row a limit in columns: the label, the bar, the number in the footer's words and the reset
    private static IEnumerable<ContextReport.Row> Table(IReadOnlyList<Allowance> limits, int width, Theme theme, GlyphSet g)
    {
        var labels = limits.Select(a => TermText.Field(a.Label, LabelCap, g)).ToList();
        var phrases = limits.Select(InputFrame.AllowancePhrase).ToList();
        var resets = limits.Select(a => a.ResetAt is { } at ? "resets " + Clock(at) : "").ToList();
        var labelW = labels.Max(UnicodeWidth.Of);
        var phraseW = phrases.Max(UnicodeWidth.Of);
        var resetW = resets.Max(UnicodeWidth.Of);
        var room = width - 2 - labelW - Gap - phraseW - (resetW > 0 ? Gap + resetW : 0) - Gap;
        var bar = limits.Any(a => Share(a) is not null) ? Math.Min(BarCells, room) : 0;
        if (bar < BarFloor) bar = 0;
        var gap = new string(' ', Gap);

        for (var i = 0; i < limits.Count; i++)
        {
            //bars on neighbouring rows touch and read as one block
            if (i > 0) yield return new ContextReport.Row("", "");
            var ink = InputFrame.AllowanceLow(limits[i]) ? Theme.Warn : Theme.Bright;
            var line = new ReportLine().Add(ReportLine.PadR(labels[i], labelW) + gap, theme, null);
            if (bar > 0 && Share(limits[i]) is { } share)
            {
                var spent = SpentCells(share, bar);
                line.Add(ReportLine.Repeat(g.Block, spent), theme, ink).Add(ReportLine.Repeat(g.Shade, bar - spent), theme, Theme.Rule).Add(gap, theme, null);
            }
            else if (bar > 0) line.Add(new string(' ', bar) + gap, theme, null);
            //the number is padded only before a reset, so a row with none ends at its last word
            if (resets[i].Length > 0) line.Add(ReportLine.PadR(phrases[i], phraseW), theme, ink).Add(gap, theme, null).Add(resets[i], theme, Theme.Dim);
            else line.Add(phrases[i], theme, ink);
            yield return line.Indent(2);
        }
    }

    //when the numbers were taken, or why there are none. null over rows that carry no time
    private static string? Source(UsageFigures f) =>
        (f.ReadAt ?? f.ResponseAt) is { } at ? "read " + Clock(at)
        : !f.HasReader ? (f.Local ? Gatto.Repl.Repl.LocalAllowance : NoAllowance)
        : f.Rows.Count == 0 ? NothingRead
        : null;

    //the share spent, known only for the two shapes that report what is spent
    internal static double? Share(Allowance a) => a.Shape switch
    {
        AllowanceShape.Percent when a.UsedPercent is int p => p / 100.0,
        AllowanceShape.UsedOfTotal when a.Used is long used && a.Total is long total and > 0 => (double)used / total,
        _ => null,
    };

    //a little spent never draws as none and nearly all never draws as all
    internal static int SpentCells(double share, int cells)
    {
        share = Math.Clamp(share, 0, 1);
        var n = (int)Math.Round(share * cells, MidpointRounding.AwayFromZero);
        if (share > 0 && n == 0) n = 1;
        if (share < 1 && n == cells) n = cells - 1;
        return n;
    }

    internal static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
