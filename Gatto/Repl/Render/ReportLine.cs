using Gatto.Terminal;

namespace Gatto.Repl.Render;

//a row built from coloured runs, keeping its painted and its visible forms together. the /context and /usage blocks are made of these
internal sealed class ReportLine
{
    private readonly System.Text.StringBuilder _rendered = new();
    private readonly System.Text.StringBuilder _visible = new();

    public ReportLine Add(string text, Theme theme, RgbColor? colour, bool bold = false)
    {
        if (text.Length == 0) return this;
        _rendered.Append(colour is { } c ? theme.Paint(text, c, bold: bold) : text);
        _visible.Append(text);
        return this;
    }

    public ReportLine Append(ReportLine other)
    {
        _rendered.Append(other._rendered);
        _visible.Append(other._visible);
        return this;
    }

    public ReportLine Pad(int cells)
    {
        var gap = cells - UnicodeWidth.Of(_visible.ToString());
        if (gap > 0) { _rendered.Append(' ', gap); _visible.Append(' ', gap); }
        return this;
    }

    public ContextReport.Row Indent(int cells) =>
        new(new string(' ', cells) + _rendered, (new string(' ', cells) + _visible).TrimEnd());

    internal static string Repeat(string s, int n) => n <= 0 ? "" : string.Concat(Enumerable.Repeat(s, n));
    internal static string PadR(string s, int n) => s + new string(' ', Math.Max(0, n - UnicodeWidth.Of(s)));
    internal static string PadL(string s, int n) => new string(' ', Math.Max(0, n - UnicodeWidth.Of(s))) + s;
}
