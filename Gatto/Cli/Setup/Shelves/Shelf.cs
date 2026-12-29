using Gatto.Core.Acquire;
using Gatto.Core.Hardware;
using Gatto.Core.Models;
using Gatto.Terminal;

namespace Gatto.Cli.Setup.Shelves;

//composed here and painted by ScreenPainter, so the shelf is a screen like any other rather than a second wizard
internal static class Shelf
{
    private const string Indent = "  ";


    //the mark where the keys are, ❯, and › for what is remembered, one pair the whole wizard shares
    private static string HereOf(GlyphSet g) => g.Prompt + " ";
    //a function of the set for HereOf's reason, since a const cannot read one
    private static string PickOf(GlyphSet g) => $"{g.Angle} ";
    private const string NoMark = "  ";

    //wide enough for the header and its sort mark, with the values ending under the mark
    private const int ParamsColumn = 8;
    private const int SizeQuantColumn = 14;
    private const int KindColumn = 8;
    private const int RunsColumn = 9;

    //everything the model column is measured against: the mark, the digits, the fixed columns and the gaps between them
    private const int Chrome =
        2
        + 2 + ParamsColumn
        + 2 + SizeQuantColumn
        + 2 + KindColumn
        + 1;

    //what the runs column adds when the machine has one
    private const int RunsChrome = 2 + RunsColumn;

    //eight cells for the Hub have-mark word, the width of ● loaded, the wider of the two
    private const int HaveColumn = 8;

    private const int HaveChrome = 2 + HaveColumn;

    //the LOCAL cell holds one glyph and the word moves to the pane, a word-wide cell left the pane too narrow
    private const int HaveGlyphChrome = 2 + 1;

    //what this row already is to the user. the facts were aligned to the rows at construction, so a mark can't pair with another name
    internal static HaveMark Have(ShelfView v, int i) =>
        v.Facts is { } fs && i < fs.Count ? fs[i].Have : HaveMark.None;

    private static bool AnyHaveMark(ShelfView v)
    {
        for (var i = 0; i < v.Rows.Count; i++) if (Have(v, i) != HaveMark.None) return true;
        return false;
    }

    //one tail column, and the have-mark outranks the fit mark in it. a shelf with no runs column pays for it only when a mark appears
    private static int TailChrome(ShelfView v) =>
        FitMarks.HasRunsColumn(v.Shape) ? RunsChrome
        : !AnyHaveMark(v) ? 0
        : v.Source == ShelfSource.Local ? HaveGlyphChrome
        : HaveChrome;

    //every row of the frame that is not a model, so a frame that gains or loses chrome changes this. the pane is out of the sum, it sits beside the table
    internal const int FrameRows = 15;

    //the row budget for this terminal height. zero or less means the height is unknown, so answer the plain default with at least one row
    public static int RowBudget(int height) =>
        height <= 0 ? HubSearch.DefaultRowBudget : Math.Max(1, height - FrameRows);

    //the families ladder and the publisher slot. the publisher is its own labelled control, since it selects a different axis than the family
    public static PaintedRow Chips(ShelfView v, int chip, Region focus, int width,
        GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var focused = focus == Region.Families;
        var runs = new List<Run> { new(Indent) };
        var families = v.Families ?? [];

        for (var i = 0; i < families.Count; i++)
        {
            if (i > 0) runs.Add(new Run($" {g.Dot} ", RunInk.Dim));
            //a press on a chip moves the chip cursor to it and toggles it, its separators answer nothing
            var chipTag = new HitTag(HitKind.Chip, Index: i, Area: Region.Families);
            if (focused && i == chip)
            {
                runs.Add(new Run(HereOf(glyphs ?? GlyphSet.Unicode), RunInk.Accent));
                runs.Add(new Run(families[i], RunInk.Bright, chipTag));
            }
            else
            {
                //a typed search lifts the family, so no chip is active while one is showing. the chips row reads Searched and the count line reads Lift
                var active = !v.Searched && Lights(v, families, families[i]);
                runs.Add(new Run(families[i], active ? RunInk.Accent : RunInk.Dim, chipTag));
            }
        }

        if (v.Searched) runs.Add(new Run("   (search active)", RunInk.Dim));

        //on a local shelf the folder takes the publisher slot, and the path is cut from the front like the pane's
        if (v.Source == ShelfSource.Local)
            return v.Folder is not { Length: > 0 } dir ? new PaintedRow(runs)
                //the local slot is never focused, it names a folder and opens nothing so it stays out of the ring
                : Slot(runs, "folder  ", Pane.PathTail(dir, FolderSlot, glyphs ?? GlyphSet.Unicode),
                       width, focused: false, g);

        return new PaintedRow(runs);
    }

    //a chip is lit when its family is in the lit set, and all when every family is. a shelf with no set lights its one family
    private static bool Lights(ShelfView v, IReadOnlyList<string> families, string chip)
    {
        if (v.Lit is not { } lit) return string.Equals(chip, v.Family, StringComparison.OrdinalIgnoreCase);
        var every = families.Where(f => !string.Equals(f, "all", StringComparison.OrdinalIgnoreCase)).ToList();
        return string.Equals(chip, "all", StringComparison.OrdinalIgnoreCase)
            ? every.Count > 0 && every.All(f => lit.Contains(f, StringComparer.OrdinalIgnoreCase))
            : lit.Contains(chip, StringComparer.OrdinalIgnoreCase);
    }

    //the folder slot's budget, 34 cells of path before the cut from the front starts
    private const int FolderSlot = 34;

    //one composer for both slots, so their spacing can't drift. a focused slot shows the mark and never a caret
    private static PaintedRow Slot(List<Run> runs, string label, string value, int width,
        bool focused, GlyphSet g)
    {
        //a focused slot draws the mark and no caret, the footer's Enter pick is the affordance the zone needs
        var mark = focused ? HereOf(g) : "";
        var left = string.Concat(runs.Select(r => r.Text));
        var right = $"{mark}{label}{value}";
        //the slot is right-aligned content, so the gap is measured from the inset width like the banner and the footer
        var gap = Math.Max(1, Margins.Inside(width) - UnicodeWidth.Of(left) - UnicodeWidth.Of(right));
        return new PaintedRow([
            .. runs,
            new Run(new string(' ', gap)),
            .. focused ? (IReadOnlyList<Run>)[new Run(mark, RunInk.Accent)] : [],
            new Run(label, RunInk.Dim),
            new Run(value, focused ? RunInk.Bright : RunInk.Plain)]);
    }

    //the empty block's own indent, deeper than the table's since it holds prose under a heading
    private const string EmptyIndent = "       ";

    //a local file name is capped at 24 cells with an ellipsis. a repo name never is, since it is an identifier the user may retype
    private const int LocalNameCap = 24;

    private static string Name(ShelfView v, ModelRow r, GlyphSet g) =>
        v.Source == ShelfSource.Local ? TermText.TruncateCells(Name(v, r), LocalNameCap, g) : Name(v, r);

    //the model column takes the widest name on screen, after a local name is capped
    internal static int ModelWidth(ShelfView v, GlyphSet g) =>
        v.Rows.Count == 0 ? 0 : v.Rows.Max(r => UnicodeWidth.Of(Name(v, r, g)));

    //the table's share of the row, divider included. the size and quant column is counted at the width the rows are padded to rather than its constant
    internal static int LeftWidth(ShelfView v, GlyphSet g) =>
        ModelWidth(v, g) + Chrome - SizeQuantColumn + SizeQuantWidth(v) - ParamsColumn + ParamsWidth(v) + TailChrome(v);

    //the ruled column, or the widest cell shown, since a size label such as 397B-A17B is wider than any count the Hub prints
    private static int ParamsWidth(ShelfView v) =>
        v.Rows.Count == 0 ? ParamsColumn : Math.Max(ParamsColumn, v.Rows.Max(r => UnicodeWidth.Of(ShelfTable.ParamsCell(r))));

    //the pane's column, or 0 when it would be narrower than Pane.MinWidth. the table's width decides it, so long names fold the shelf sooner
    internal static int PaneWidth(ShelfView v, int width, GlyphSet g)
    {
        //the divider and the space after it take two cells off the pane
        var pane = width - LeftWidth(v, g) - 2;
        return pane >= Pane.MinWidth ? pane : 0;
    }

    //the table, one row per model plus its header. the rows arrive ordered and are never sorted here, the order is settled elsewhere
    public static IReadOnlyList<PaintedRow> Table(ShelfView v, int row, bool focused,
        GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var mw = ModelWidth(v, g);
        //a loading view does not know the machine yet, so its header has no runs column until the rows land
        var runs = !v.Loading && FitMarks.HasRunsColumn(v.Shape);
        var tail = Math.Max(0, TailChrome(v) - 2);
        //the size-quant cell takes the widest pair shown, because Pane.Cells pads and never clips, so a narrow cell pushes every column after it
        var sqw = SizeQuantWidth(v);
        var sw = SizeWidth(v);
        //the params header carries the sort's direction, largest first until a click turns it
        var paramsHeader = "params " + (v.SmallestFirst is true ? g.CaretUp : g.Caret);
        //the header's params word is the sort's click target, so it is its own run and its padding is not
        var pw = ParamsWidth(v);
        var paramsPad = new string(' ', Math.Max(0, pw - UnicodeWidth.Of(paramsHeader)));
        var rows = new List<PaintedRow>
        {
            new([
                new Run(Indent + Pane.Cells("model", mw) + "  " + paramsPad, RunInk.Dim),
                new Run(paramsHeader, RunInk.Dim, new HitTag(HitKind.ParamsHeader), Joined: true),
                new Run("  "
                    //the TUI shelf composes its own header, separate from ShelfTable's, so a fix to one header must be made in both
                    + Pane.Cells($"size {(glyphs ?? GlyphSet.Unicode).Dot} quant", sqw) + "  "
                    + Pane.Cells("kind", KindColumn)
                    + (runs ? "  runs" : ""),
                    RunInk.Dim, Joined: true)]),
        };

        //the two groups are named only on a card, when both have rows and the engine's order stands, since a flat or re-sorted list has no groups
        var grouped = Grouped(v);

        //the rows the window scrolled past are counted as the ones below it are
        if (v.MoreAbove > 0)
            rows.Add(PaintedRow.Of(Indent + $"{g.Ellipsis} {v.MoreAbove} more above", RunInk.Dim));

        for (var i = 0; i < v.Rows.Count; i++)
        {
            var r = v.Rows[i];
            if (grouped && (i == 0 || v.Rows[i - 1].Fit != r.Fit))
            {
                if (i > 0) rows.Add(PaintedRow.Of(""));
                rows.Add(PaintedRow.Of(Indent + GroupHeading(r.Fit, v.Source), RunInk.Dim));
            }
            var number = "";
            var body = Pane.Cells(Name(v, r, g), mw) + "  "
                     + Pane.Right(ShelfTable.ParamsCell(r), pw) + "  "
                     + Pane.Cells(SizeQuant(r, sw), sqw) + "  "
                     + Pane.Cells(Structure(v, i), KindColumn);

            var cells = new List<Run>();
            if (i == row && focused)
            {
                cells.Add(new Run(HereOf(glyphs ?? GlyphSet.Unicode) + number + body, RunInk.Accent));
            }
            else if (i == row)
            {
                cells.Add(new Run(PickOf(g), RunInk.Dim));
                cells.Add(new Run(number + body, RunInk.Bright));
            }
            else
            {
                cells.Add(new Run(NoMark + number));
                cells.Add(new Run(body, RunInk.Plain));
            }

            //one tail column, and the have-mark outranks the fit mark since what the user already has changes what Enter means
            if (tail > 0)
            {
                var have = Have(v, i);
                cells.Add(new Run("  "));
                if (have != HaveMark.None)
                {
                    cells.Add(new Run(HaveMarks.Glyph(have, g), HaveMarks.Ink(have)));
                    //the LOCAL shelf takes the glyph alone, since the cell must stay one cell wide. its word is on the pane and in the count line's legend
                    cells.Add(new Run(
                        Pane.Cells(v.Source == ShelfSource.Local ? "" : " " + HaveMarks.Word(have), tail - 1),
                        RunInk.Dim));
                }
                else if (runs)
                {
                    var mark = FitMarks.Of(r.Fit, v.Shape, g);
                    cells.Add(new Run(mark.Glyph, mark.Ink));
                    cells.Add(new Run(Pane.Cells(mark.Word.Length > 0 ? " " + mark.Word : "", tail - 1),
                        RunInk.Dim));
                }
                else
                {
                    //an unmarked row on a shelf that has the column still owes it the cells, or the divider moves left on that row alone
                    cells.Add(new Run(new string(' ', tail)));
                }
            }

            //the row's index on the full shelf names it, never its painted line, since headings sit between rows and the window scrolls
            var rowTag = new HitTag(HitKind.Row, Index: v.MoreAbove + i, Area: Region.List);
            //the row under the keys sits on the band, the table's cells only, since the pane beside it is another area
            rows.Add(new PaintedRow([.. cells.Select(c => c with { Tag = rowTag, Band = i == row && focused })]));
        }

        //the rows the budget left off are counted, since a list that just stops reads as a complete one
        if (v.MoreBelow > 0)
            rows.Add(PaintedRow.Of(Indent + $"{g.Ellipsis} {v.MoreBelow} more below", RunInk.Dim));

        return rows;
    }

    //the table splits by where its rows run only on a discrete card, in the engine's order, when two of the card, the split and memory have rows. the local shelf counts too big as one more, since it keeps those rows in its order
    internal static bool Grouped(ShelfView v) =>
        v.Groups ?? FitMarks.HasRunsColumn(v.Shape) && !v.Lift && v.SmallestFirst is null
        && v.Rows.Select(x => x.Fit).Where(f => f is FitRegime.FitsGpu or FitRegime.FitsSplit or FitRegime.FitsRamOnly
            || f == FitRegime.DoesNotFit && v.Source == ShelfSource.Local).Distinct().Count() >= 2;

    //the table's rows that are not models, its header and the more-below line, which sit beside the pane as the models do
    internal const int TableChrome = 2;

    //where a group of rows runs, said as the drawn page says it. the Hub's memory is fastest first because the engine orders it by what is read per token, the local shelf's is largest first
    internal static string GroupHeading(FitRegime fit, ShelfSource source = ShelfSource.Hub) => fit switch
    {
        FitRegime.FitsGpu => "on the graphics card",
        FitRegime.FitsSplit => "on the card and in memory",
        FitRegime.FitsRamOnly => source == ShelfSource.Local ? "in system memory" : "in system memory, fastest first",
        _ => "too big for this machine",
    };

    //the count line: the position and the hidden buckets by name. a bucket with a key says so, the one without stays quiet about keys
    public static string CountLine(ShelfView v, GlyphSet? glyphs, long? shownMs = null) =>
        string.Concat(CountRuns(v, glyphs, shownMs).Select(r => r.Text));

    //the count line as one run per clause, so a clause that answers a key or jumps to a regime carries its own target
    public static IReadOnlyList<Run> CountRuns(ShelfView v, GlyphSet? glyphs, long? shownMs = null, bool marks = true)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        //a zero total means the producer did not count, so report the rows in hand, smaller than the truth and never wrong
        var total = Math.Max(v.Total, v.MoreAbove + v.Rows.Count + v.MoreBelow);
        //the Range glyph, since this is a range's typography rather than a not-run mark
        var position = $"{v.MoreAbove + 1}{g.Range}{v.MoreAbove + v.Rows.Count} of {total}";

        var words = marks ? MarkWords(v, g) : null;
        if (v.Source == ShelfSource.Hub) return Tail(g, position, [.. HubClauses(v, g, shownMs), (words, null)]);

        //the LOCAL shelf's legend, and only the local shelf's, since its cells are bare glyphs. the marks it lists come from the rows on screen
        var legend = v.Source == ShelfSource.Local
            ? HaveMarks.Legend(Enumerable.Range(0, v.Rows.Count).Select(i => Have(v, i)), g)
            : null;

        if (v.ShowAll)
            return Tail(g, position, ("older and too-big rows shown, a hides them", null), (legend, null), (words, null));

        var hidden = HiddenClause(v.HiddenNewer, v.HiddenOlder, v.HiddenByFit, g);

        //the family clause stays out of the hidden list. that filter is lifted with "all", so its number can't sit under a sentence naming "a"
        var family = FamilyClause(v.HiddenByFamily);

        return Tail(g, position, (hidden, new HitTag(HitKind.Clause, Key: "a")), (family, null), (legend, null), (words, null));
    }

    //the words of each mark a listed file carries, on the count row, since the footer sheds a long legend whole
    internal static string? MarkWords(ShelfView v, GlyphSet g) =>
        MarkParts(v, g) is { Count: > 0 } parts ? string.Join($" {g.Dot} ", parts) : null;

    private static List<string> MarkParts(ShelfView v, GlyphSet g)
    {
        var marks = v.Rows.Select((r, i) => SearchRow.ListedMarks(r, v.Facts?.ElementAtOrDefault(i)))
            .Aggregate(default(MarkSet), (all, m) => all.Or(m));
        var parts = new List<string>();
        if (marks.Tested) parts.Add($"{g.Tested} {SearchRow.TestedWords}");
        if (marks.PassedHere) parts.Add($"{g.PassedHere} {SearchRow.PassedHereWords}");
        if (marks.FailedHere) parts.Add($"{g.FailedHere} {SearchRow.FailedHereWords}");
        return parts;
    }

    //the mark words sit beside the count when they fit and on rows of their own when not, so no word is cut
    private static IReadOnlyList<PaintedRow> CountRows(ShelfView v, GlyphSet g, long? shownMs, int width)
    {
        var whole = CountRuns(v, g, shownMs);
        var rows = new List<PaintedRow>();
        if (width <= 0 || UnicodeWidth.Of(Indent + string.Concat(whole.Select(r => r.Text))) <= width || MarkParts(v, g).Count == 0)
        {
            rows.Add(new PaintedRow([whole[0] with { Text = Indent + whole[0].Text }, .. whole.Skip(1)]));
            return rows;
        }
        var count = CountRuns(v, g, shownMs, marks: false);
        rows.Add(new PaintedRow([count[0] with { Text = Indent + count[0].Text }, .. count.Skip(1)]));
        var line = "";
        foreach (var part in MarkParts(v, g))
        {
            var joined = line.Length == 0 ? part : $"{line} {g.Dot} {part}";
            if (line.Length > 0 && UnicodeWidth.Of(Indent + joined) > width)
            {
                rows.Add(PaintedRow.Of(Indent + line, RunInk.Dim));
                joined = part;
            }
            line = joined;
        }
        rows.Add(PaintedRow.Of(Indent + line, RunInk.Dim));
        return rows;
    }

    //the hub shelf's clauses: what is measured and what a adds, or under a how many rows each regime holds, then why the search stopped short
    private static (string?, HitTag?)[] HubClauses(ShelfView v, GlyphSet g, long? shownMs)
    {
        var clauses = new List<(string?, HitTag?)>();
        if (v.Lift)
        {
            //a count without the runs column counts the card and memory together, so its jump looks for either
            var fitting = FitMarks.HasRunsColumn(v.Shape)
                ? [(v.OnCard, FitRegime.FitsGpu, (IReadOnlySet<FitRegime>)new HashSet<FitRegime> { FitRegime.FitsGpu }),
                   (v.Split, FitRegime.FitsSplit, new HashSet<FitRegime> { FitRegime.FitsSplit }),
                   (v.InMemory, FitRegime.FitsRamOnly, new HashSet<FitRegime> { FitRegime.FitsRamOnly })]
                : new[] { (v.OnCard + v.InMemory, FitRegime.FitsGpu,
                    (IReadOnlySet<FitRegime>)new HashSet<FitRegime> { FitRegime.FitsGpu, FitRegime.FitsRamOnly }) };
            foreach (var (n, fit, regimes) in fitting.Append((v.TooBig, FitRegime.DoesNotFit, new HashSet<FitRegime> { FitRegime.DoesNotFit })))
                if (n > 0) clauses.Add(($"{n} {FitMarks.Of(fit, v.Shape, g).Text}", new HitTag(HitKind.RegimeJump, Regimes: regimes)));
        }
        else if (v.MoreBehind)
        {
            clauses.Add(("a show all", new HitTag(HitKind.Clause, Key: "a")));
        }
        clauses.Add((ShelfBinding.StoppedClause(v, shownMs), null));
        return [.. clauses];
    }

    //what another family chip is holding, and "all" shows it. both the chip's sentence and the count line end in this clause
    internal static string? FamilyClause(int hiddenByFamily) =>
        hiddenByFamily > 0 ? $"{hiddenByFamily} in other families, all shows them" : null;

    //what the shelf is holding back and the key that shows it, newest first and never summed. null when nothing is held back
    internal static string? HiddenClause(int newer, int older, int tooBig, GlyphSet g)
    {
        var parts = new List<string>();
        if (newer > 0) parts.Add($"{newer} newer");
        if (older > 0) parts.Add($"{older} older");
        if (tooBig > 0) parts.Add($"{tooBig} too big");
        return parts.Count == 0 ? null : $"{string.Join($" {g.Dot} ", parts)}, a shows all";
    }

    //the count line's clauses joined by the one separator, skipping the empty ones, so a fourth clause is not a rewrite of the third
    private static IReadOnlyList<Run> Tail(GlyphSet g, string position, params (string? Text, HitTag? Tag)[] clauses)
    {
        //untagged text stays one run, so the row paints as the one string it was before it carried targets
        var runs = new List<Run>();
        var plain = new System.Text.StringBuilder(position);
        foreach (var (text, tag) in clauses)
        {
            if (text is not { Length: > 0 }) continue;
            plain.Append($" {g.Dot} ");
            if (tag is null) { plain.Append(text); continue; }
            runs.Add(new Run(plain.ToString(), RunInk.Dim, Joined: runs.Count > 0));
            plain.Clear();
            runs.Add(new Run(text, RunInk.Dim, tag, Joined: true));
        }
        if (plain.Length > 0) runs.Add(new Run(plain.ToString(), RunInk.Dim, Joined: runs.Count > 0));
        return runs;
    }

    //the resume row is option 0 above the table, so the models start at option 1 while it is drawn. an empty shelf lists every option below itself
    internal static int Lead(ShelfView v) => v.Rows.Count > 0 && v.Resume is { Length: > 0 } ? 1 : 0;

    //the resume row's own lines, the row and the blank under it, which the row window pays for
    internal const int LeadRows = 2;

    private static PaintedRow ResumeLine(string resume, bool marked, bool focused, GlyphSet g)
    {
        var tag = new HitTag(HitKind.EscapeRow, Index: 0, Area: Region.List, Answer: SetupFlow.ResumePausedFetch);
        return marked && focused
            ? new PaintedRow([new Run(HereOf(g) + resume, RunInk.Accent, tag)]).Banded()
            : new PaintedRow([new Run(marked ? PickOf(g) : NoMark, RunInk.Dim, tag),
                new Run(resume, marked ? RunInk.Bright : RunInk.Plain, tag)]);
    }

    //the whole middle of the screen: chips, the table beside its pane, the count line. file is -1 for the row's own publisher, open -1 for none open
    public static IReadOnlyList<PaintedRow> Body(
        ShelfView v, int row, int chip, int file, Region focus, int width, int open = -1,
        GlyphSet? glyphs = null, PaintedRow? working = null, long? shownMs = null, int paneRows = 0,
        bool onResume = false)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        //the facts list must line up with the rows. a copy that sets only Rows keeps the old facts, and the readers below guard the index so a short list goes unnoticed
        if (v.Facts is { } aligned && aligned.Count != v.Rows.Count)
            throw new ArgumentException(
                $"a shelf carries one ModelFacts per row: {v.Rows.Count} rows, {aligned.Count} facts",
                nameof(v));

        //a view with no families has no family default to report, so the chips row is left out rather than drawn as bare indent
        var rows = v.NothingFetched
            ? []
            : new List<PaintedRow>
            {
                Chips(v, chip, focus, width, glyphs),
                PaintedRow.Of(""),
            };

        //a loading shelf draws the table's header with the purr and the step line where the rows will be
        if (v.Loading)
        {
            rows.AddRange(Table(v, row, focused: false, glyphs));
            rows.Add(PaintedRow.Of(""));
            rows.Add(PaintedRow.Of(""));
            if (working is { } purr) rows.Add(purr);
            return rows;
        }

        //an empty shelf keeps the chips row above, because a search that found nothing still has a family default to report
        if (v.Rows.Count == 0)
        {
            foreach (var line in v.Empty ?? [])
                rows.Add(PaintedRow.Of(line.Length == 0 ? "" : EmptyIndent + line));
            return rows;
        }

        if (Lead(v) > 0)
        {
            rows.Add(ResumeLine(v.Resume!, onResume, focus == Region.List, g));
            rows.Add(PaintedRow.Of(""));
        }

        var table = Table(v, row, focus == Region.List, glyphs);
        var pane = PaneWidth(v, width, g);

        //the resume row has no model to describe, so its pane is blank at the first model's height and the frame does not move
        if (pane > 0 && onResume)
        {
            var height = Pane.Rows(v.Rows[0], v.Facts is { Count: > 0 } first ? first[0] : null, v.Shape, pane, glyphs: glyphs,
                holdFilesBlock: v.Facts is { } any && any.Any(f => f.Publishers is { Count: > 0 }),
                maxRows: paneRows > 0 ? Math.Max(paneRows, table.Count) : 0).Count;
            rows.AddRange(Beside(table, [.. Enumerable.Repeat(PaintedRow.Of(""), height)], LeftWidth(v, g), paneFocused: false, g));
        }
        else if (pane > 0 && row >= 0 && row < v.Rows.Count)
        {
            var facts = v.Facts is { } fs && row < fs.Count ? fs[row] : null;
            //the publishers block keeps its height on a shelf where some row has publishers. a shelf with none draws it for no row, so the frame cannot move
            var anyFiles = v.Facts is { } all && all.Any(f => f.Publishers is { Count: > 0 });
            rows.AddRange(Beside(
                table,
                Pane.Rows(v.Rows[row], facts, v.Shape, pane, file, focus == Region.Files, open, glyphs,
                    holdFilesBlock: anyFiles, maxRows: paneRows > 0 ? Math.Max(paneRows, table.Count) : 0),
                LeftWidth(v, g),
                focus == Region.Files, g));
        }
        else
        {
            rows.AddRange(table);
        }

        rows.Add(PaintedRow.Of(""));
        rows.AddRange(CountRows(v, g, shownMs, width));

        //below the pane's threshold the facts move under the count line, since the count belongs with the table it describes
        if (pane == 0 && row >= 0 && row < v.Rows.Count)
            rows.AddRange(Pane.Fold(v.Rows[row],
                v.Facts is { } ff && row < ff.Count ? ff[row] : null,
                v.Shape, width, focus == Region.Files, file, g));

        return rows;
    }

    //the purr and the step line, indented to where a row's text starts. the elapsed is the face's own measurement, so the line quotes no fixed number
    public static PaintedRow LoadingRow(string step, long elapsedMs, GlyphSet? glyphs)
    {
        var g = glyphs ?? GlyphSet.Unicode;
        var ms = Math.Max(0, elapsedMs);
        return new PaintedRow([
            new Run(Indent + Gatto.Repl.Render.Chrome.Cats.Face(g) + " "
                + Gatto.Repl.Render.Chrome.PurrFrames.Short.At(ms), RunInk.Accent),
            new Run("   " + (step.Length > 0 ? $"{step} {g.Dot} " : "")
                + Gatto.Repl.Render.Chrome.ChromeTicker.FormatElapsed(ms), RunInk.Dim)]);
    }

    //two columns with a divider between them, as many rows as the taller side has. the divider accents when the keys are in the pane
    private static IReadOnlyList<PaintedRow> Beside(
        IReadOnlyList<PaintedRow> left, IReadOnlyList<PaintedRow> right, int leftWidth, bool paneFocused,
        GlyphSet g)
    {
        var rows = new List<PaintedRow>();
        for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
        {
            var l = i < left.Count ? left[i] : PaintedRow.Of("");
            var r = i < right.Count ? right[i] : PaintedRow.Of("");
            var gap = Math.Max(0, leftWidth - UnicodeWidth.Of(l.Text));
            rows.Add(new PaintedRow([
                .. l.Runs,
                new Run(new string(' ', gap)),
                new Run($"{g.Box.Vertical}", paneFocused ? RunInk.Accent : RunInk.Dim),
                new Run(" "),
                .. r.Runs]));
        }
        return rows;
    }

    //where the keys start. the door for a search that found nothing or a shelf with no ladder, the chips row for a chip
    public static Region Opening(ShelfView v) =>
        //a loading shelf opens on the list, so Esc arms at once as it does on a shelf with rows
        v.Rows.Count > 0 || v.Loading ? Region.List
            : !v.Searched && v.Families is { Count: > 0 } ? Region.Families
            : Region.Search;

    //the shelf's Tab ring, empty regions left out, and the search region only where the screen takes typing
    public static IReadOnlyList<Region> Regions(ShelfView v, int width, int row, bool hasDoor)
    {
        //the test is no families rather than no rows, an empty search still has a ladder and keeps all five keys
        if (v.NothingFetched) return [Region.Search];

        //the strip is not a Tab stop, and the slot sits between the families and the list as the chips row reads
        List<Region> ring = [Region.Families, Region.List];
        if (HasFiles(v, row)) ring.Add(Region.Files);
        //the search region joins the ring only where there is a door, since a zone offering nothing is a Tab stop that changes nothing
        if (hasDoor) ring.Add(Region.Search);
        return ring;
    }

    internal static bool HasFiles(ShelfView v, int row) =>
        v.Facts is { } fs && row >= 0 && row < fs.Count
        && (fs[row].Files is { Count: > 0 } || fs[row].Publishers?.Any(p => p.Files.Count > 0) == true);

    //m is labelled with its destination. atList is what Esc does on the list, since the shelf cannot know where it is
    public static IReadOnlyList<FooterKey> Keys(FocusRing ring, ShelfSource source,
        string atList = "leave", bool searchKey = false, GlyphSet? glyphs = null,
        bool lift = false, bool sourceKey = true, bool lifted = false) =>
    [
        //every key is read off the ring, so the row cannot advertise one that goes nowhere. the two hints hold their shed rank and go first
        .. ring.HasSecondArea ? (IReadOnlyList<FooterKey>)[new("Tab", "area", Shed: 2)] : [],
        .. ring.Has(Region.List)
            ? (IReadOnlyList<FooterKey>)[new((glyphs ?? GlyphSet.Unicode).ArrowsKey, "move", Shed: 1)]
            : [],
        //the word on Enter follows what Enter does in that zone, so the row says choose, pick or next as the keys move
        .. ring.Has(Region.List)
            //three words for three deeds: choose commits and moves on, pick commits and stays, next moves on with what is already committed
            ? (IReadOnlyList<FooterKey>)[new("Enter",
                ring.Current is Region.Files ? "choose"
                    : "next")]
            : [],
        //the m key is offered only where no typing door takes the letters, otherwise it would be typed rather than answered
        .. sourceKey ? (IReadOnlyList<FooterKey>)[new("m", source == ShelfSource.Local ? "hub" : "local")] : [],
        //the question mark searches, offered on the hub shelf only, and the key arm reads the same predicate OffersSearch
        .. searchKey ? (IReadOnlyList<FooterKey>)[new("?", "search")] : [],
        //a lifts the fit filter, and it is offered only where OffersLift says so. the count line promises the key, this row answers it
        .. lift ? (IReadOnlyList<FooterKey>)[new("a", lifted ? "show less" : "show all")] : [],
        //the Esc key is not a region and always has a deed, so it survives every collapse. m leads d, so the two keys that change the view come first
        new("Esc", ring.EscVerb(atList)),
    ];

    //the model's own name, which no publisher prefixes
    private static string Name(ShelfView v, ModelRow r) => r.Model;

    //the ruled column, or what the widest row needs. a cell narrower than its content pushes the columns after it, since Pane.Cells pads and never clips
    private static int SizeQuantWidth(ShelfView v) =>
        v.Rows.Count == 0
            ? SizeQuantColumn
            : Math.Max(SizeQuantColumn, v.Rows.Max(r => UnicodeWidth.Of(SizeQuant(r, SizeWidth(v)))));

    //the widest size shown, so every quant token starts in one column
    private static int SizeWidth(ShelfView v) =>
        v.Rows.Count == 0 ? 0 : v.Rows.Max(r => UnicodeWidth.Of(SearchRow.Gb(SearchRow.RowBytes(r))));

    //an unconventional filename shows the size alone, the token rule lives in QuantToken.Of
    private static string SizeQuant(ModelRow r, int sizeWidth)
    {
        var gb = SearchRow.Gb(SearchRow.RowBytes(r));
        return QuantToken.Of(SearchRow.RowFileName(r)) is { Length: > 0 } q ? $"{Pane.Cells(gb, sizeWidth)} {q}" : gb;
    }

    //the structure cell is view data, read from the producer's facts. an empty cell means the producer said nothing about that row
    private static string Structure(ShelfView v, int i) =>
        v.Facts is { } fs && i < fs.Count ? fs[i].Structure ?? "" : "";
}
