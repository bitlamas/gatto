using System.Text.RegularExpressions;
using Gatto.Core.Client;
using Gatto.Core.Tools;
using Gatto.Repl.Render.Syntax;
using Gatto.Terminal;

namespace Gatto.Repl.Render;

//never cache rows, render from the logical inputs at any width, keep the one blank row in LeadingBlank and leave painted rows painted
public abstract record TranscriptItem
{
    private bool _collapsed;

    //the setter bumps Rev so a selection invalidates, but only on a real change, since the auto-collapse sets the default even when it matches
    public bool Collapsed { get => _collapsed; set { if (_collapsed != value) { _collapsed = value; Rev++; } } }

    //a per-item revision that only grows, bumped by Collapsed and by an in-place content change. a live selection clears when a Rev it snapshotted diverges
    public int Rev { get; private set; }

    //bump Rev for an in-place content change, such as the open item gaining a streamed line. the extend branch of AppendOpenLine calls it
    internal void MarkContentChanged() => Rev++;

    //set at append time, true for every item but the first, and it renders as one blank row above the item
    public bool LeadingBlank { get; set; }

    //true for an item that stands directly under the one above it with no blank row between, an answer under its command
    public virtual bool Joins(TranscriptItem above) => false;

    //the item's rows, width-reentrant and self-contained with their own SGR codes, the blank separator row first when LeadingBlank is set
    public IReadOnlyList<string> Render(int width, Theme theme, GlyphSet? glyphs)
    {
        var body = RenderBody(width, theme, glyphs);
        if (!LeadingBlank) return body;
        var rows = new List<string>(body.Count + 1) { "" };
        rows.AddRange(body);
        return rows;
    }

    //each kind draws its own rows here, the blank separator above them comes from Render
    protected abstract IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs);

    //one entry per rendered row, Continuation marks a row that continues the line above and PrefixCells counts the wrap chrome a rejoin drops
    public IReadOnlyList<RowWrap> RowWraps(int width, Theme theme, GlyphSet? glyphs)
    {
        var body = RowWrapsBody(width, theme, glyphs);
        if (!LeadingBlank) return body;
        var wraps = new List<RowWrap>(body.Count + 1) { new RowWrap(false, 0) };   //the separator row is its own line
        wraps.AddRange(body);
        return wraps;
    }

    //the default, every body row is its own logical line. a wrapping item overrides it from the same tagged primitive, so rows and wrap metadata can't drift
    protected virtual IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        RenderBody(width, theme, glyphs).Select(_ => new RowWrap(false, 0)).ToList();
}

//an item no message can derive, saved as its own event record right after its After anchor. a null After puts it before any message
public abstract record EventItem(ChatMessage? After) : TranscriptItem;

//derivable kinds, no linkage and re-derived from chat records on replay

public sealed record AssistantBlockItem(IReadOnlyList<string> RawLines, string Role) : TranscriptItem
{
    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.ProseRun(RawLines, theme, Role, width, glyphs);

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.ProseRunTagged(RawLines, theme, Role, width, glyphs).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//never saved and omitted on replay, a live-session item. it streams full while open, and a collapsed one renders a 1-row summary with the Elapsed at close
public sealed record ReasoningItem(IReadOnlyList<string> RawLines) : TranscriptItem
{
    //how long the reasoning block ran, stamped when the block closes
    public TimeSpan Elapsed { get; set; }

    //true while the block streams and false once it closes. a collapsed block shows the capped preview while streaming and the 1-row summary once it is closed
    public bool Streaming { get; set; } = true;

    //set when the user toggles the block by hand, so the config default is not applied at close and the choice sticks
    public bool UserToggled { get; set; }

    //the first reasoning blocks of a session show a click teaser on the summary. it is off for later blocks, the user has learned the click by then
    public bool ClickHint { get; set; }

    private bool _betweenTools;

    //set when a tool call follows this block and one came before it, so the closed row shows the thought's first line
    public bool BetweenTools { get => _betweenTools; set { if (_betweenTools != value) { _betweenTools = value; MarkContentChanged(); } } }

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        (Streaming, Collapsed) switch
        {
            (true, true) => ItemRender.ReasoningCapped(RawLines, theme, width, glyphs),                          //capped first-N preview while thinking
            (false, true) when BetweenTools && ItemRender.ReasoningGlanceRow(RawLines, Elapsed, theme, width, glyphs ?? GlyphSet.Unicode) is { } glance => glance,
            (false, true) => ItemRender.ReasoningCollapsedRow(Elapsed, theme, width, ClickHint, glyphs),         //the 1-row summary of a finished block
            (true, false) => ItemRender.ReasoningRows(RawLines, theme, width),                           //streaming and expanded, the plain full rows following live
            (false, false) => ItemRender.ReasoningExpanded(RawLines, Elapsed, theme, width, ClickHint, glyphs),   //expanded and closed, the ▾ thought line over the full rows
        };

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        ((Streaming, Collapsed) switch
        {
            (true, true) => ItemRender.ReasoningCappedTagged(RawLines, theme, width, glyphs),
            //the 1-row summary can never wrap, so it is a single false entry and needs no tagged primitive
            (false, true) => new[] { new RenderedRow("", false) },
            (true, false) => ItemRender.ReasoningRowsTagged(RawLines, theme, width),
            (false, false) => ItemRender.ReasoningExpandedTagged(RawLines, Elapsed, theme, width, ClickHint, glyphs),
        }).Select(r => new RowWrap(r.Continuation, r.PrefixCells, r.LeadCells)).ToList();
}

//a false HasResult marks a torn-turn call with no ⎿ gloss row. the gloss arrives already painted, while Name and Args are untrusted and sanitized in Render
public record ToolBlockItem(string Name, string Args, string Gloss, bool HasResult, string Role) : TranscriptItem
{
    //the full tool result text, from the live result or from the tool record on replay. its rail shows only when the block is open and the text is not empty
    public string FullResult { get; init; } = "";

    //a denied or cancelled call tints its ● with Theme.Err, an auto-approved one gets a dim follow-up row. the live path sets both, they stay null on replay
    public RgbColor? BulletTint { get; init; }

    //the dim row naming the scope an auto-approved call was granted
    public string? FollowUp { get; init; }

    //the full shell command a block opens to show, with the line breaks kept. the call supplies it, nothing is saved, and it is empty for any other tool
    public string FullArgs { get; init; } = "";

    //the unpainted gloss the tool returned, which the shell row reads its exit code from. null keeps the painted gloss as given
    public string? RawGloss { get; init; }

    private ShellView _view;
    private int? _outputTop;
    private int _commandFromTail;
    private ShellOutput? _output;

    //the open view, read only while the block is open
    public ShellView View { get => _view; set { if (_view != value) { _view = value; MarkContentChanged(); } } }

    //the first output line the window shows, the block's rest position until the user moves it
    public int OutputTop { get => _outputTop ?? RestTop; set { if (OutputTop != value) { _outputTop = value; MarkContentChanged(); } } }   //a value equal to what shows changes nothing, the rest position stays unset

    //an edit rests on its first change that adds a row, every other block at its first row
    private int RestTop => Name == "edit_file" && HasResult ? ToolBody.RestTop(Body.Rows, ToolWindow.Height) : 0;

    //back to the rest position, so a closed block or a show less opens where the block first rested
    public void ResetTop() { if (_outputTop is not null) { _outputTop = null; MarkContentChanged(); } }

    //how many rows above the tail the command window rests, so a resize keeps the tail in view
    public int CommandFromTail { get => _commandFromTail; set { if (_commandFromTail != value) { _commandFromTail = value; MarkContentChanged(); } } }

    public virtual bool IsShell => Name == "shell" && FullArgs.Length > 0;

    //the result row's pieces, so the link sits between the words and the token count. null keeps the painted gloss with no link
    public ToolGlossParts? Parts { get; init; }

    //the link shows when opening shows text the row does not hold. a write or an edit opens to its own rows, and a search with no match opens to its own words
    private bool Linkable => !Refused && (Name is "write_file" or "edit_file" ? Body.Rows.Count > 0
        : !string.IsNullOrWhiteSpace(FullResult) && !(Name is "grep" or "glob" && FullResult == Globbing.NoMatches));

    //the link's words on a closed block, set by the model from how many blocks before it could open, and the triangle alone when false
    public bool LinkWords { get; set; } = true;

    //a theme for the count alone, since at an unbounded width no colour changes whether a block opens
    private static readonly Theme CountTheme = new(new TermCaps(true, true));

    //whether the block opens with the width unbounded, so the model counts it as it is appended by the rule that draws the link
    internal bool CanOpen => Opens(0, CountTheme, GlyphSet.Unicode);

    public ToolRowLayout LinkLayout(int width, Theme theme, GlyphSet? glyphs) => LinkLayout(width, theme, glyphs, !Collapsed);

    private ToolRowLayout LinkLayout(int width, Theme theme, GlyphSet? glyphs, bool open)
    {
        //a row with no pieces has no room for a link, so what opens is left to the body
        if (Parts is null || !HasResult) return new ToolRowLayout(Gloss, HasResult ? 1 : -1, 0, 0, Opens: true);
        var g = glyphs ?? GlyphSet.Unicode;
        var parts = Grep is { } gp ? Parts with { Words = GrepRowsRender.Words(gp, theme, g), Tok = gp.Matches.Count == 0 ? "" : Parts.Tok }
            : Name == "write_file" && !Failed && WriteContent is not null ? Parts with { Words = WriteWords(Body.Rows.Count, RawGloss, theme, g) }
            : Name == "edit_file" && !Failed && Body.Diff is { } diff ? Parts with { Words = EditWords(diff, theme, g) }
            : Parts;
        return ToolResultRow.Layout(parts, Linkable, open, LinkWords, width, theme, g);
    }

    //the pattern of a grep call, so the open rows can mark what it matched. the call supplies it, nothing is saved
    public string? GrepPattern { get; init; }

    //the file line the first row of a read shows. the call supplies it, nothing is saved
    public int BodyStart { get; init; } = 1;

    //an ask_user call's arguments, kept so the block can show the questions, read from the call on both paths and never saved
    public string? AskArgs { get; init; }

    //an edit's two strings, a write's content and the file's language, read from the call's arguments on both paths and never saved
    public string? EditOld { get; init; }
    public string? EditNew { get; init; }
    public string? WriteContent { get; init; }
    public CodeLanguage FileLanguage { get; init; }

    //where an edit landed in its file, from the result on the live path and from the record on replay
    public EditView? EditAt { get; init; }

    //the call failed, was denied or was cancelled, from the result on the live path and from the record on replay
    public bool IsError { get; init; }

    //a write or an edit that did not happen shows its result text, never the change it asked for
    private bool Failed => IsError || Parts?.Error is not null;

    private sealed record BodyKey(string Name, string FullResult, string? RawGloss, int BodyStart, string? GrepPattern, bool HasResult, bool Error,
        bool Failed, string? EditOld, string? EditNew, string? WriteContent, CodeLanguage Language, EditView? EditAt, string? AskArgs);

    //the grep parse, the body rows, the marks and a write's roles, built together from the inputs they are keyed on
    private sealed record BodyCache(BodyKey Key, GrepParse? Grep, IReadOnlyList<ToolBodyRow> Rows, Regex? Marks, SpanRole[]? Roles, int[]? Offsets, EditDiff? Diff,
        bool Wrap = false);   //an ask's rows wrap in the window

    private BodyCache? _body;

    //built once and assigned in one statement, a copy made with a changed result rebuilds since the key differs
    private BodyCache Body
    {
        get
        {
            var key = new BodyKey(Name, FullResult, RawGloss, BodyStart, GrepPattern, HasResult, Parts?.Error is not null,
                Failed, EditOld, EditNew, WriteContent, FileLanguage, EditAt, AskArgs);
            if (_body is { } b && b.Key == key) return b;
            var grep = Name == "grep" && HasResult && Parts is { Error: null } ? GrepRows.Parse(FullResult) : null;
            var diff = Name == "edit_file" && !Failed && EditOld is { } o && EditNew is { } n ? Diff(o, n, EditAt) : null;
            var ask = Name == "ask_user" && HasResult && !Failed ? AskRows.Parse(AskArgs, FullResult) : null;
            IReadOnlyList<ToolBodyRow> rows = diff is not null ? ToolBody.Edit(diff, EditAt)
                : Name is "write_file" or "edit_file" ? ChangeBody()
                : Parts?.Error is not null ? ToolBody.Plain(FullResult, error: true)
                : ask is not null ? ToolBody.Ask(ask)
                : grep is not null ? ToolBody.Grep(grep)
                : Name is "grep" or "glob" && FullResult == Globbing.NoMatches ? Array.Empty<ToolBodyRow>()
                : Name == "read_file" ? ToolBody.ReadFile(FullResult, RawGloss, BodyStart) ?? ToolBody.Plain(FullResult)
                : ToolBody.Plain(FullResult);
            SpanRole[]? roles = null;
            int[]? offsets = null;
            if (Name == "write_file" && !Failed && FileLanguage != CodeLanguage.None && rows.Count > 0)
            {
                //classified whole, so a string that spans two rows keeps its colour on both
                var clean = rows.Select(r => TermText.Sanitize(r.Text)).ToList();
                roles = SyntaxHighlight.Roles(FileLanguage, string.Join("\n", clean));
                offsets = new int[clean.Count];
                for (var i = 1; i < clean.Count; i++) offsets[i] = offsets[i - 1] + clean[i - 1].Length + 1;
            }
            var built = new BodyCache(key, grep, rows, grep is null ? null : GrepRowsRender.Marks(GrepPattern), roles, offsets, diff, Wrap: ask is not null);
            _body = built;
            return built;
        }
    }

    //a write's content, or the result text when the call did not happen, or nothing when the arguments hold no change
    private IReadOnlyList<ToolBodyRow> ChangeBody() =>
        Failed ? ToolBody.Plain(FullResult, error: true)
        : Name == "write_file" && WriteContent is { } c ? ToolBody.Write(c)
        : Array.Empty<ToolBodyRow>();

    private static EditDiff Diff(string oldS, string newS, EditView? at)
    {
        var (o, n) = EditLocate.Lines(oldS, newS, at);
        return LineDiff.Of(o, n);
    }

    //the words of a successful edit's row, the counts taken from its diff
    private static string EditWords(EditDiff d, Theme theme, GlyphSet g) =>
        theme.Paint(g.Ok, Theme.Ok) + " " + theme.Paint($"edited {g.Dot} +{d.Added} -{d.Removed}"
            + (d.Changes > 1 ? $" {g.Dot} {Gatto.Core.Plural.Of(d.Changes, "change")}" : ""), Theme.Dim);

    //the footer's count of the changes the window does not hold whole, a change cut by its edge counted
    private static Func<int, int, string?> OtherChanges(IReadOnlyList<ToolBodyRow> body)
    {
        var runs = new List<(int Start, int End)>();
        for (var i = 0; i < body.Count; i++)
        {
            if (body[i].Kind is not (BodyKind.Added or BodyKind.Removed) || (i > 0 && body[i - 1].Kind is BodyKind.Added or BodyKind.Removed)) continue;
            var end = i;
            while (end + 1 < body.Count && body[end + 1].Kind is BodyKind.Added or BodyKind.Removed) end++;
            runs.Add((i, end));
        }
        return (top, shown) =>
        {
            var others = runs.Count(r => r.Start < top || r.End >= top + shown);
            return others > 0 ? Gatto.Core.Plural.Of(others, "other change") : null;
        };
    }

    //the painter of a write's rows, each row painted from the roles of the whole content at its own offset
    private Func<int, string, int, int, string>? WritePainter(BodyCache body, Theme theme)
    {
        if (body.Roles is not { } roles || body.Offsets is not { } offsets || !theme.TrueColor) return null;
        var language = FileLanguage;
        return (i, text, start, length) =>
            i < offsets.Length && offsets[i] + text.Length <= roles.Length
                ? theme.PaintRuns(SyntaxHighlight.Runs(text, new ArraySegment<SpanRole>(roles, offsets[i], text.Length), start, length), Theme.CodeBlockFg, language)
                : theme.Paint(text.Substring(start, length), Theme.CodeBlockFg);
    }

    //the words of a successful write's row, the count taken from the rows the window shows and the verb from the tool's gloss. a record from before the gloss said overwrote reads wrote
    private static string WriteWords(int lines, string? gloss, Theme theme, GlyphSet g) =>
        theme.Paint(g.Ok, Theme.Ok) + " " + theme.Paint(
            $"{(gloss?.StartsWith("overwrote ", StringComparison.Ordinal) == true ? "overwrote" : "wrote")} {g.Dot} {Gatto.Core.Plural.Of(lines, "line")}", Theme.Dim);

    //null for any other tool, a failed call, or text that is not the tool's
    private GrepParse? Grep => Body.Grep;

    //every tool block but a shell opens to the window
    public bool Windowed => !IsShell;

    //something to open, the window's rows for a windowed block and the result or the command for the others
    public bool HasBody => Windowed ? Body.Rows.Count > 0 : FullResult.Length > 0 || FullArgs.Length > 0;

    //a denied or a cancelled call, the two outcomes that paint the bullet red
    public bool Refused => BulletTint == Theme.Err;

    //opening must show what the closed block's result row does not hold at this width, and a refused call never opens
    public bool Opens(int width, Theme theme, GlyphSet? glyphs) =>
        !Refused && HasBody && (IsShell ? ShellLayout(width, theme, glyphs).Opens : LinkLayout(width, theme, glyphs, open: false).Opens);

    public void ResetView() { View = ShellView.Window; ResetTop(); CommandFromTail = 0; }

    //moves the output window by n notch units, a positive n toward the first row, and returns the units it used
    public int ScrollWindow(int n)
    {
        var (top, used) = ToolWindow.Step(IsShell ? ShellBlockRender.Entries(Output) : Body.Rows, OutputTop, n);
        OutputTop = top;
        return used;
    }

    //the rows and their map for every tool block, the one layout the paint, the mouse and the keys read
    public ShellBlockLayout Layout(int width, Theme theme, GlyphSet? glyphs)
    {
        if (IsShell) return ShellLayout(width, theme, glyphs);
        var g = glyphs ?? GlyphSet.Unicode;
        var link = LinkLayout(width, theme, glyphs);
        //the head rows are cut to the window here, so the layout the mouse reads is the row the frame draws
        var rows = ItemRender.ToolRows(Name, Args, link.Gloss, HasResult, theme, Role, BulletTint, FollowUp, glyphs)
            .Select(r => new RenderedRow(width > 0 ? TermText.TruncateCells(r, width, glyphs: g) : r, false)).ToList();
        var body = Body;
        int outputFirst = -1, shown = 0, footerRow = -1, actionStart = 0, actionEnd = 0;
        var action = ShellAction.None;
        var hides = body.Rows.Count > ToolWindow.Height;
        if (!Collapsed && body.Rows.Count > 0)
        {
            var unit = body.Rows.Any(r => r.Kind is BodyKind.Heading or BodyKind.Note) ? "row" : "line";
            var marks = body.Grep is not null ? GrepRowsRender.Painter(body.Marks, theme) : WritePainter(body, theme);
            var part = body.Diff is not null ? OtherChanges(body.Rows) : null;
            var window = ToolWindow.Layout(new WindowInput(body.Rows, NumbersAlways: true, unit, Marks: marks, FooterPart: part, Wrap: body.Wrap), new WindowState(View, OutputTop), width, theme, g);
            outputFirst = rows.Count;
            shown = window.Shown;
            if (window.FooterRow >= 0) footerRow = outputFirst + window.FooterRow;
            (actionStart, actionEnd, action, hides) = (window.ActionStart, window.ActionEnd, window.Action, window.Hides);
            rows.AddRange(window.Rows);
        }
        return new ShellBlockLayout(rows, -1, 0, 0, link.ResultRow, link.LinkStart, link.LinkEnd,
            outputFirst, shown, body.Rows.Count, footerRow, actionStart, actionEnd, action, hides);
    }

    //the parse is width-free and the result never changes, so it is read once
    private ShellOutput Output => _output ??= ShellOutput.Parse(FullResult);

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Layout(width, theme, glyphs).Rows.Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Layout(width, theme, glyphs).Rows.Select(r => new RowWrap(r.Continuation, r.PrefixCells, r.LeadCells)).ToList();

    public virtual ShellBlockLayout ShellLayout(int width, Theme theme, GlyphSet? glyphs) =>
        ShellBlockRender.Layout(
            new ShellBlockInput(FullArgs, Output, FullResult.Length, RawGloss, Gloss, HasResult, Role, BulletTint, FollowUp, LinkWords: LinkWords),
            new ShellBlockState(Collapsed, View, OutputTop, CommandFromTail), width, theme, glyphs ?? GlyphSet.Unicode);

}

//a background task's end as a shell block, headed by its own line under the system marker. the record holds no command
public sealed record BackgroundEndItem : ToolBlockItem
{
    public BackgroundEndItem(string head, string gloss, string role) : base("shell", "", gloss, HasResult: true, role) => Head = head;

    //the record's first line, which names the task, its cause and how long it ran
    public string Head { get; }

    //the block shows its output the shell way though no command is held, so the window, the link and the keys are the ones a shell block has
    public override bool IsShell => true;

    //the shell layout with its head row swapped, so every row the mouse and the keys map stays where the shell block puts it
    public override ShellBlockLayout ShellLayout(int width, Theme theme, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var layout = base.ShellLayout(width, theme, glyphs);
        var rows = layout.Rows.ToList();
        //the record holds the middle dot as written, and the row draws the glyph set's own
        var line = theme.Paint(g.Notice + " " + TermText.Sanitize(Head).Replace($" {GlyphSet.Unicode.Dot} ", $" {g.Dot} "), Theme.Warn);
        rows[0] = new RenderedRow(width > 0 ? TermText.TruncateCells(line, width, glyphs: g) : line, false);
        return layout with { Rows = rows };
    }

    //the block from the record, collapsed, its output the text after the head line and its gloss the record's
    public static BackgroundEndItem From(ChatMessage record, Theme theme, GlyphSet? glyphs, string role)
    {
        var parts = (record.Content ?? "").Split('\n', 2);
        var output = parts.Length > 1 ? parts[1] : "";
        var stored = new ToolResult(output, record.IsError, record.Gloss);
        return new BackgroundEndItem(parts[0], ItemRender.ToolGloss(stored, theme, glyphs), role)
        {
            Collapsed = true,
            FullResult = output,
            RawGloss = record.Gloss,
            Parts = ItemRender.ToolGlossParts(stored, theme, glyphs),
            IsError = record.IsError,
        };
    }
}

//a watched letter on its own band, never the user's. folded it is four rows at most, its head, from, re and kind, one body row and the link
public sealed record LetterItem(LetterText Letter) : TranscriptItem
{
    //the fields a folded letter's header shows, the rest wait for the open block
    private static readonly string[] FoldedKeys = ["from", "re", "kind"];

    //the block from a record the watch wrote, folded
    public static LetterItem From(ChatMessage record) =>
        new(LetterText.Parse(record.Watch ?? "", record.Content ?? "")) { Collapsed = true };

    //a body that fits its one folded row has nothing to open, the fields the fold leaves out stay in the file and the record
    public bool Opens(int width) => Hidden(width) > 0;

    private int Hidden(int width) => Math.Max(0, BodyRows(width).Count - 1);

    //each body line wrapped under the hang, a blank line kept as a blank row
    private List<RenderedRow> BodyRows(int width)
    {
        var budget = width > 2 ? width - 2 : 0;
        var rows = new List<RenderedRow>();
        foreach (var line in Letter.Body)
        {
            var segs = SoftWrap.Wrap(TermText.Sanitize(line), budget, budget);
            for (var i = 0; i < segs.Count; i++)
                rows.Add(new RenderedRow(segs[i].Text, i > 0, i > 0 ? GutterWrap.Hang.Length : 0));
        }
        return rows;
    }

    private List<RenderedRow> Rows(int width, Theme theme, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var budget = width > 2 ? width - 2 : 0;
        string Cut(string s, int max) => max > 0 ? TermText.TruncateCells(s, max, glyphs: g) : s;
        string Band(string painted) => theme.Ground(painted, Theme.LetterBg);
        var rows = new List<RenderedRow>
        {
            new(Band(theme.Paint(Cut(g.Notice + " " + TermText.Sanitize(LetterText.Head(Letter.Path)), width), Theme.Warn)), false),
        };
        var open = !Collapsed;
        var fields = Letter.Fields.Where(f => open || FoldedKeys.Contains(f.Key)).Select(f => TermText.Sanitize($"{f.Key}: {f.Value}")).ToList();
        if (fields.Count > 0)
        {
            var meta = string.Join($" {g.Dot} ", fields);
            //the folded header keeps one row, the open one wraps so every field shows
            var segs = open ? SoftWrap.Wrap(meta, budget, budget) : [new WrapSeg(Cut(meta, budget), meta.Length)];
            for (var i = 0; i < segs.Count; i++)
                rows.Add(new(Band(GutterWrap.Hang + theme.Paint(segs[i].Text, Theme.Dim)), i > 0, i > 0 ? GutterWrap.Hang.Length : 0));
        }
        //the body takes the dim ink, so the operator's white and the link's words never read as the letter's prose
        var body = BodyRows(width);
        if (open)
            foreach (var r in body) rows.Add(r with { Text = Band(GutterWrap.Hang + theme.Paint(r.Text, Theme.Dim)) });
        else if (Letter.Body.Count > 0)
            rows.Add(new(Band(GutterWrap.Hang + theme.Paint(Cut(TermText.Sanitize(Letter.Body[0]), budget), Theme.Dim)), false));
        if (Opens(width))
        {
            var lead = $"{g.Elbow} " + (open ? "" : $"{g.Ellipsis} {Hidden(width)} more {g.Dot} ");
            var link = open ? ShellBlockRender.CollapseWords : ShellBlockRender.ExpandWords;
            rows.Add(new(Band(GutterWrap.Hang + theme.Paint(lead, Theme.Dim) + theme.Paint(link, Theme.Thought)), false));
        }
        return rows;
    }

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//the links a reply cited that the session never showed the model, folded as a letter folds: the links that fit one row, then a row with how many more. never saved, so a resume draws none, and never cut
public sealed record CitedItem(IReadOnlyList<string> Links) : TranscriptItem
{
    public const string Head = "cited, not seen this session: ";

    //a link is drawn without its scheme, and sanitized since the model wrote it
    internal static string Drawn(string link) =>
        TermText.Sanitize(link.StartsWith("https://", StringComparison.Ordinal) ? link[8..] : link.StartsWith("http://", StringComparison.Ordinal) ? link[7..] : link);

    //a row of links that fit has nothing to open, and the count reads the width alone, so an open row stays a focus stop
    public bool Opens(int width) => Hidden(width) > 0;

    private int Hidden(int width) => Links.Count - Fitting(width, GlyphSet.Unicode).Count;

    //the links the head's row holds. a first link too long for it is held whole and wraps, since the link is what the row is for
    private List<string> Fitting(int width, GlyphSet g)
    {
        var room = width - 2 - UnicodeWidth.Of(Head);
        var sep = $" {g.Dot} ";
        var shown = new List<string>();
        var used = 0;
        foreach (var link in Links.Select(Drawn))
        {
            var cost = (shown.Count > 0 ? UnicodeWidth.Of(sep) : 0) + UnicodeWidth.Of(link);
            if (used + cost > room) break;
            shown.Add(link);
            used += cost;
        }
        if (shown.Count == 0 && Links.Count > 0) shown.Add(Drawn(Links[0]));
        return shown;
    }

    private List<RenderedRow> Rows(int width, Theme theme, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var sep = $" {g.Dot} ";
        var marker = theme.Paint(g.Notice, Theme.Warn) + " ";
        var rows = new List<RenderedRow>();
        var shown = Collapsed || !Opens(width) ? Fitting(width, g) : [.. Links.Select(Drawn)];
        //the links wrapped under the hang as a system row wraps, the head in the system ink and the links dim
        var budget = width > 2 ? width - 2 : 0;
        var segs = SoftWrap.Wrap(Head + string.Join(sep, shown), budget, budget);
        for (var i = 0; i < segs.Count; i++)
        {
            var text = segs[i].Text;
            var painted = i == 0 && text.StartsWith(Head, StringComparison.Ordinal)
                ? theme.Paint(Head, Theme.Warn) + theme.Paint(text[Head.Length..], Theme.Dim)
                : theme.Paint(text, i == 0 ? Theme.Warn : Theme.Dim);
            rows.Add(new((i == 0 ? marker : GutterWrap.Hang) + painted, i > 0, i > 0 ? GutterWrap.Hang.Length : 0));
        }
        if (Opens(width))
        {
            var lead = $"{g.Elbow} " + (Collapsed ? $"{g.Ellipsis} {Hidden(width)} more {g.Dot} " : "");
            var link = Collapsed ? ShellBlockRender.ExpandWords : ShellBlockRender.CollapseWords;
            rows.Add(new(GutterWrap.Hang + theme.Paint(lead, Theme.Dim) + theme.Paint(link, Theme.Thought), false));
        }
        return rows;
    }

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//the pictures a tool read, one dim row per image under the system marker, drawn from the record live and on restore. the picture itself is never drawn
public sealed record ImageBlockItem(IReadOnlyList<string> Lines) : TranscriptItem
{
    //one line per image the record carries, then what its line says it did not send
    public static ImageBlockItem From(ChatMessage record) =>
        new([.. (record.Images ?? []).Select(i => $"image {i.Name}, {i.Size}"),
             .. (record.Content ?? "").Split("; ").Where(s => s.Length > 0 && !s.StartsWith("images read this round: ", StringComparison.Ordinal))]);

    private List<RenderedRow> Rows(int width, Theme theme, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var rows = new List<RenderedRow>();
        for (var i = 0; i < Lines.Count; i++)
            rows.AddRange(i == 0
                ? GutterWrap.RowsTagged(theme.Paint(g.Notice, Theme.Dim) + " ", g.Notice + " ", TermText.Sanitize(Lines[i]), width, s => theme.Paint(s, Theme.Dim))
                : GutterWrap.RowsTagged(GutterWrap.Hang, GutterWrap.Hang, TermText.Sanitize(Lines[i]), width, s => theme.Paint(s, Theme.Dim)));
        return rows;
    }

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Rows(width, theme, glyphs).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

public sealed record UserEchoItem(IReadOnlyList<string> RawLines) : TranscriptItem
{
    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.UserEchoRows(RawLines, theme, width, glyphs);

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.UserEchoRowsTagged(RawLines, theme, width, glyphs).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//event kinds, anchored and saved as event records

//one of gatto's own listings, holding its TableSpec so the columns are measured again at any width. no chat record can rebuild one, so it is saved as an event
public sealed record ListingItem(TableSpec Spec, ChatMessage? After) : EventItem(After)
{
    //the name stays Aligned so a private Render of the same signature can't hide the base member, the two return different things
    private IReadOnlyList<RenderedRow> Aligned(int width, Theme theme) =>
        TableLayout.AlignedRows(Spec, theme, width);

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Aligned(width, theme).Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Aligned(width, theme).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//what a row of gatto's own says about itself: plain, an aside, look at this, or it did not work
public enum SystemTone { Plain, Dim, Warn, Fail }

//the ink of a piece of a row, where the caller knows the pieces. a plain piece takes the row's tone
public enum SystemInk { Plain, Bright, Dim, Command }

public readonly record struct SystemSpan(string Text, SystemInk Ink);

//a row and its tone, what a command's handler answers. a plain string is a plain row
public readonly record struct SystemLine(string Text, SystemTone Tone = SystemTone.Plain)
{
    //the same text in inked pieces, null when the row has one ink
    public IReadOnlyList<SystemSpan>? Spans { get; init; }

    //the list this row heads
    public SystemList? List { get; init; }

    //the row and its list for a surface with no fold
    public IEnumerable<string> PlainRows(GlyphSet g, int width) => List is { } list ? [Text, .. list.PlainRows(g, width)] : [Text];

    public static implicit operator SystemLine(string text) => new(text);

    public override string ToString() => Text;
}

//where the row stands: on its own, or in the block that answers a typed command
public enum SystemPlace { Notice, AnswerHead, AnswerRow }

public sealed record SystemLineItem(string Text, ChatMessage? After) : EventItem(After)
{
    //a row about this launch alone, never saved, so a resumed session does not replay it under its own launch's row
    public bool Transient { get; init; }

    public SystemTone Tone { get; init; }

    public SystemPlace Place { get; init; }

    //the typed line this row answers, null on a notice. no chat record holds it, so the row carries it into the file
    public string? Command { get; init; }

    public IReadOnlyList<SystemSpan>? Spans { get; init; }

    private readonly SystemList? _list;

    //the list under this row, folded from the start when it is longer than the window
    public SystemList? List { get => _list; init { _list = value; Collapsed = Opens; } }

    //the first row the folded window shows
    public int Top { get; private set; }

    public bool Opens => List is { } list && SystemListRender.Folds(list);

    public void ResetTop() { if (Top != 0) { Top = 0; MarkContentChanged(); } }

    //moves the folded window by n rows, a positive n toward the first, and returns the rows it used
    public int ScrollWindow(int n)
    {
        if (List is not { } list || !Opens || !Collapsed) return 0;
        var top = Math.Clamp(Top - n, 0, SystemListRender.MaxTop(list));
        var used = Top - top;
        if (used != 0) { Top = top; MarkContentChanged(); }
        return used;
    }

    //the rows and their map, the one layout the paint, the mouse and the keys read
    public SystemListLayout Layout(int width, Theme theme, GlyphSet? glyphs)
    {
        var head = ItemRender.SystemRowsTagged(Text, theme, width, glyphs, Tone, Place, Spans);
        return List is { } list
            ? SystemListRender.Layout(head, list, Collapsed, Top, width, theme, glyphs ?? GlyphSet.Unicode)
            : new(head, head.Count, 0, -1, 0, 0, ShellAction.None);
    }

    public override bool Joins(TranscriptItem above) => Place switch
    {
        SystemPlace.AnswerHead => above is UserEchoItem,
        SystemPlace.AnswerRow => above is SystemLineItem { Place: not SystemPlace.Notice },
        _ => above is SystemLineItem { Place: SystemPlace.Notice },
    };

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        Layout(width, theme, glyphs).Rows.Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        Layout(width, theme, glyphs).Rows.Select(r => new RowWrap(r.Continuation, r.PrefixCells, r.LeadCells)).ToList();
}

public sealed record CompletionItem(string Text, ChatMessage? After) : EventItem(After)
{
    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.CompletionRows(Text, theme, width);
}

//the lead of a /compact run, the previous session summary, drawn as a dim block
public sealed record SessionLeadItem(string Text, ChatMessage? After) : EventItem(After)
{
    //what the memory piggyback did, saved beside the summary and never drawn. it is null on a lead from a resume or an auto-compact
    public Gatto.Core.Memory.MemoryBankOutcome? Memory { get; init; }

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.ThoughtPlainRowsTagged(Text.Split('\n'), theme, width).Select(r => r.Text).ToList();

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs) =>
        ItemRender.ThoughtPlainRowsTagged(Text.Split('\n'), theme, width).Select(r => new RowWrap(r.Continuation, r.PrefixCells)).ToList();
}

//gatto's own painted content, already render-ready, so Render emits the rows verbatim
public sealed record CommandEchoItem(IReadOnlyList<string> LogicalRows, ChatMessage? After) : EventItem(After)
{
    //chrome that regenerates every launch, so the store skips it and it is never saved, otherwise it piles up on every resume. a /help echo stays false
    public bool Transient { get; init; }

    //a dim line wrapped at the width it is drawn at, so a narrow window keeps every word and a resize wraps it again
    public string? DimText { get; init; }

    //the figures of a committed /context report, so the item draws again at any width and the session file can carry them
    public Gatto.Core.Loop.ContextFigures? Context { get; init; }

    //the same for a committed /usage block
    public Gatto.Core.Client.UsageFigures? Allowance { get; init; }

    private Gatto.Core.Aside? _aside;

    //a note at the right edge of the last row, set to null by its owner when its time is up
    public Gatto.Core.Aside? Aside { get => _aside; set { if (_aside != value) { _aside = value; MarkContentChanged(); } } }

    //the cells kept clear between the row's own text and the note
    private const int AsideGap = 2;

    //the wording of the note that fits beside the last row at this width, longest first, null when none does
    private string? Fitting(IReadOnlyList<string> rows, int width)
    {
        if (Aside is not { } aside || rows.Count == 0) return null;
        var used = UnicodeWidth.Of(TermText.StripAnsiForWidth(rows[^1]));
        return new[] { aside.Text, aside.Short, aside.Least }.FirstOrDefault(t => t is not null && used + AsideGap + UnicodeWidth.Of(t) <= width);
    }

    //the blank row and the note's own row under the item, for a note that must be seen and fits no wording, else empty
    private List<RenderedRow> KeptRows(IReadOnlyList<string> rows, int width, Theme theme, GlyphSet? glyphs) =>
        Aside is { Keep: true } aside && Fitting(rows, width) is null
            ? [new RenderedRow("", false), .. ItemRender.SystemRowsTagged(aside.Short, theme, width, glyphs, SystemTone.Warn, SystemPlace.Notice)]
            : [];

    protected override IReadOnlyList<string> RenderBody(int width, Theme theme, GlyphSet? glyphs)
    {
        if (DimText is { } text) return SoftWrap.Wrap(TermText.Sanitize(text), width, width).Select(s => theme.Paint(s.Text, Theme.Dim)).ToList();
        if (Context is { } figures) return [.. Gatto.Repl.Render.ContextReport.Unhung(figures, width, theme, glyphs ?? GlyphSet.Unicode).Select(r => GutterWrap.Hang + r)];
        if (Allowance is { } usage) return [.. Gatto.Repl.Render.UsageReport.Unhung(usage, width, theme, glyphs ?? GlyphSet.Unicode).Select(r => GutterWrap.Hang + r)];
        var rows = ItemRender.Verbatim(LogicalRows, width);
        return [.. WithAside(rows, width, theme), .. KeptRows(rows, width, theme, glyphs).Select(r => r.Text)];
    }

    //the wording that fits goes at the right edge, in the warning colour with its tail dim or else dim. a window too narrow for any leaves the rows alone
    private IReadOnlyList<string> WithAside(IReadOnlyList<string> rows, int width, Theme theme)
    {
        if (Aside is not { } aside || Fitting(rows, width) is not { } fits) return rows;
        var used = UnicodeWidth.Of(TermText.StripAnsiForWidth(rows[^1]));
        var tail = fits == aside.Text && aside.Tail.Length > 0 && fits.EndsWith(aside.Tail, StringComparison.Ordinal) ? aside.Tail : "";
        var painted = aside.Warn
            ? theme.Paint(fits[..^tail.Length], Theme.Warn) + (tail.Length > 0 ? theme.Paint(tail, Theme.Dim) : "")
            : theme.Paint(fits, Theme.Dim);
        return [.. rows.Take(rows.Count - 1), rows[^1] + new string(' ', width - used - UnicodeWidth.Of(fits)) + painted];
    }

    protected override IReadOnlyList<RowWrap> RowWrapsBody(int width, Theme theme, GlyphSet? glyphs)
    {
        if (DimText is { } text) return SoftWrap.Wrap(TermText.Sanitize(text), width, width).Select((_, i) => new RowWrap(i > 0, 0)).ToList();
        if (Context is not null || Allowance is not null || Aside is not { Keep: true }) return base.RowWrapsBody(width, theme, glyphs);
        var rows = ItemRender.Verbatim(LogicalRows, width);
        var kept = KeptRows(rows, width, theme, glyphs);
        return kept.Count == 0
            ? base.RowWrapsBody(width, theme, glyphs)
            : [.. rows.Select(_ => new RowWrap(false, 0)), .. kept.Select(r => new RowWrap(r.Continuation, r.PrefixCells, r.LeadCells))];
    }
}
