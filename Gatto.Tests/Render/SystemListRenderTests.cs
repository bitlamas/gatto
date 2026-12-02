using Gatto.Core.Client;
using Gatto.Core.Session;
using Gatto.Repl.Render;
using Gatto.Terminal;
using Xunit;

namespace Gatto.Tests.Render;

//a list under its heading: the columns, the fold past five rows, the footer and the session record
public class SystemListRenderTests
{
    private static readonly Theme T = new(new TermCaps(true, true));

    private static string Bare(string row) => TermText.StripAnsiForWidth(row);

    private static SystemList Many(int n) =>
        new([.. Enumerable.Range(1, n).Select(i => new SystemListRow(i == 1, "ext" + i.ToString("00"), "", "does thing " + i))], "extension");

    private static SystemLineItem Item(SystemList list, string head = "someone/tools, 1 of 9 installed") =>
        new(head, null) { Place = SystemPlace.AnswerHead, Command = "/extensions list", List = list };

    private static string[] Rows(SystemLineItem item, int width = 80, GlyphSet? g = null) => [.. item.Render(width, T, g ?? GlyphSet.Unicode).Select(Bare)];

    [Fact]
    public void Five_rows_stand_open_with_no_footer()
    {
        var item = Item(Many(5));
        Assert.False(item.Opens);
        var rows = Rows(item);
        Assert.Equal(6, rows.Length);
        Assert.Equal("  └ someone/tools, 1 of 9 installed", rows[0]);
        Assert.Equal("  ✓ ext01  does thing 1", rows[1]);
        Assert.Equal("    ext05  does thing 5", rows[5]);
    }

    [Fact]
    public void Six_rows_fold_to_five_and_the_footer_counts_the_rest()
    {
        var item = Item(Many(6));
        Assert.True(item.Opens);
        Assert.True(item.Collapsed);
        Assert.Equal("    … 1 more · show all", Rows(item)[6]);
        Assert.Equal(7, Rows(item).Length);
    }

    [Fact]
    public void Open_it_shows_every_row_and_names_the_count()
    {
        var item = Item(Many(98));
        item.Collapsed = false;
        var rows = Rows(item);
        Assert.Equal(100, rows.Length);
        Assert.Equal("    show less · 98 extensions", rows[99]);
    }

    [Fact]
    public void A_scrolled_window_says_what_is_above()
    {
        var item = Item(Many(9));
        Assert.Equal(-3, item.ScrollWindow(-3));
        var rows = Rows(item);
        Assert.Equal("    ext04  does thing 4", rows[1]);
        Assert.Equal("    ↑ 3 above · … 1 more · show all", rows[6]);
        Assert.Equal(-1, item.ScrollWindow(-5));
        Assert.Equal("    ↑ 4 above · show all", Rows(item)[6]);
        Assert.Equal(4, item.ScrollWindow(20));
    }

    [Fact]
    public void The_names_line_up_and_a_note_moves_its_own_row_alone()
    {
        var item = Item(new SystemList([new(true, "ink", "changed", "draws"), new(false, "longer", "", "writes")], "extension"));
        var rows = Rows(item);
        Assert.Equal("  ✓ ink     changed · draws", rows[1]);
        Assert.Equal("    longer  writes", rows[2]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(12)]
    [InlineData(30)]
    public void No_list_row_is_wider_than_the_window(int width)
    {
        var item = Item(new SystemList([.. Enumerable.Range(1, 8).Select(i => new SystemListRow(i % 2 == 0, "name" + i, "on disk", "a description that is longer than any of these windows"))], "extension"), "h");
        var layout = item.Layout(width, T, GlyphSet.Unicode);
        Assert.Equal(6, layout.Rows.Count - layout.HeadRows);
        if (width > 0)
            Assert.All(layout.Rows.Skip(layout.HeadRows), r => Assert.True(UnicodeWidth.Of(Bare(r.Text)) <= width, r.Text));
    }

    [Fact]
    public void A_long_description_is_cut_at_the_edge()
    {
        var item = Item(new SystemList([new(false, "ink", "", "a description longer than the row")], "extension"), "h");
        Assert.Equal("    ink  a descrip…", Rows(item, 19)[1]);
    }

    [Fact]
    public void Wide_characters_keep_the_columns()
    {
        var wide = char.ConvertFromUtf32(0x6587);
        var item = Item(new SystemList([new(false, wide, "", "one"), new(false, "abcd", "", "two")], "extension"));
        Assert.Equal("    " + wide + "    one", Rows(item)[1]);
        Assert.Equal("    abcd  two", Rows(item)[2]);
    }

    [Fact]
    public void A_control_byte_never_reaches_the_row()
    {
        var bell = ((char)7).ToString();
        var item = Item(new SystemList([new(false, "a" + bell, "n" + bell, "t" + bell)], "extension"));
        Assert.DoesNotContain(Rows(item), r => r.Contains(bell, StringComparison.Ordinal));
    }

    [Fact]
    public void The_old_console_has_its_own_marks()
    {
        var rows = Rows(Item(Many(7)), g: GlyphSet.Ascii);
        Assert.Equal("  + ext01  does thing 1", rows[1]);
        Assert.Equal("    ... 2 more " + GlyphSet.Ascii.Dot + " show all", rows[6]);
    }

    [Fact]
    public void A_copied_row_leaves_the_gutter_and_the_tick()
    {
        var item = Item(Many(7));
        var wraps = item.RowWraps(80, T, GlyphSet.Unicode);
        Assert.Equal(item.Render(80, T, GlyphSet.Unicode).Count, wraps.Count);
        Assert.All(wraps, w => Assert.Equal(4, w.LeadCells));
    }

    [Fact]
    public void The_action_is_where_the_footer_draws_it()
    {
        var item = Item(Many(7));
        var l = item.Layout(80, T, GlyphSet.Unicode);
        Assert.Equal("show all", Bare(l.Rows[l.FooterRow].Text)[l.ActionStart..l.ActionEnd]);
        item.Collapsed = false;
        l = item.Layout(80, T, GlyphSet.Unicode);
        Assert.Equal("show less", Bare(l.Rows[l.FooterRow].Text)[l.ActionStart..l.ActionEnd]);
    }

    [Fact]
    public void Installed_is_bright_with_a_green_tick_and_the_rest_is_grey()
    {
        var row = Item(new SystemList([new(true, "ink", "", "draws")], "extension")).Render(80, T, GlyphSet.Unicode)[1];
        Assert.Contains(T.Paint(GlyphSet.Unicode.Ok, Theme.Ok), row);
        Assert.Contains(T.Paint("ink", Theme.Bright, bold: true), row);
        Assert.Contains(T.Paint("draws", Theme.Dim), row);
    }

    [Fact]
    public void Spans_ink_their_own_words_across_a_wrap()
    {
        SystemSpan[] spans = [new("added ", SystemInk.Plain), new("someone/tools", SystemInk.Bright), new(", 98 extensions available", SystemInk.Dim)];
        var item = new SystemLineItem("added someone/tools, 98 extensions available", null) { Place = SystemPlace.AnswerHead, Command = "/x", Spans = spans };
        var rows = item.Render(30, T, GlyphSet.Unicode);
        Assert.Equal(2, rows.Count);
        Assert.Contains("added " + T.Paint("someone/tools", Theme.Bright, bold: true), rows[0]);
        Assert.Contains(T.Paint("extensions available", Theme.Dim), rows[1]);
        Assert.Equal(["  └ added someone/tools, 98", "    extensions available"], Rows(item, 30));
    }

    [Fact]
    public void The_plain_rows_never_fold()
    {
        Assert.Equal(["✓ ext01  does thing 1", "  ext02  does thing 2"], Many(9).PlainRows(GlyphSet.Unicode, 0).Take(2));
        Assert.Equal(9, Many(9).PlainRows(GlyphSet.Unicode, 0).Count);
        Assert.All(Many(9).PlainRows(GlyphSet.Unicode, 12), r => Assert.True(UnicodeWidth.Of(r) <= 12));
    }

    [Fact]
    public void A_saved_list_comes_back_folded_under_its_command()
    {
        var convo = new Conversation("sys");
        convo.Load([new ChatMessage("user", "hi")]);
        var model = new TranscriptModel("general");
        model.Append(new UserEchoItem(["hi"]));
        var after = convo.Messages[^1];
        model.Append(new UserEchoItem(["/extensions list"]));
        var item = new SystemLineItem("someone/tools, 1 of 7 installed", after)
        {
            Place = SystemPlace.AnswerHead, Command = "/extensions list", List = Many(7),
            Spans = [new("someone/tools", SystemInk.Bright), new(", 1 of 7 installed", SystemInk.Dim)],
        };
        model.Append(item);
        var before = Rows(item);
        item.Collapsed = false;
        var (_, back) = TranscriptStore.Rebuild(TranscriptStore.BuildLines(model, convo), T, "general", GlyphSet.Unicode);
        var again = Assert.IsType<SystemLineItem>(back.Items[^1]);
        Assert.IsType<UserEchoItem>(back.Items[^2]);
        Assert.True(again.Collapsed);
        Assert.Equal(before, Rows(again));
        Assert.Equal(item.Spans, again.Spans);
    }

    [Theory]
    [InlineData("\"list\":7")]
    [InlineData("\"list\":{\"rows\":[7,{}]}")]
    [InlineData("\"spans\":[7,[],[\"bright\"]]")]
    public void A_damaged_list_reads_as_its_heading(string field)
    {
        var (_, back) = TranscriptStore.Rebuild(["{\"event\":\"system\",\"text\":\"head\"," + field + "}"], T, "general", GlyphSet.Unicode);
        var rows = back.Items[0].Render(80, T, GlyphSet.Unicode);
        Assert.EndsWith("head", Bare(rows[0]));
        Assert.Single(rows);
    }

    private static string[] Resumed(params SystemLineItem[] rows)
    {
        var convo = new Conversation("sys");
        convo.Load([new ChatMessage("user", "hi")]);
        var model = new TranscriptModel("general");
        model.Append(new UserEchoItem(["hi"]));
        foreach (var row in rows)
        {
            if (row.Place == SystemPlace.AnswerHead) model.Append(new UserEchoItem([row.Command!]));
            model.Append(row with { After = convo.Messages[^1] });
        }
        var (_, back) = TranscriptStore.Rebuild(TranscriptStore.BuildLines(model, convo), T, "general", GlyphSet.Unicode);
        return [.. back.Items.Skip(1).Select(it => it is UserEchoItem e ? "> " + e.RawLines[0] : ((SystemLineItem)it).Place + " " + ((SystemLineItem)it).Text)];
    }

    private SystemLineItem Answer(string command, string text, SystemPlace place, bool transient = false) =>
        new(text, null) { Command = command, Place = place, Transient = transient };

    [Fact]
    public void A_block_whose_head_was_transient_keeps_its_own_command_on_a_resume()
    {
        Assert.Equal(["> /effort high", "AnswerHead effort: high", "> /usage", "AnswerHead 40% left", "AnswerRow resets soon"], Resumed(
            Answer("/effort high", "effort: high", SystemPlace.AnswerHead),
            Answer("/usage", "reading the allowance", SystemPlace.AnswerHead, transient: true),
            Answer("/usage", "40% left", SystemPlace.AnswerRow),
            Answer("/usage", "resets soon", SystemPlace.AnswerRow)));
    }

    [Fact]
    public void Two_of_one_command_with_transient_heads_stay_two()
    {
        Assert.Equal(["> /usage", "AnswerHead 40% left", "> /usage", "AnswerHead 39% left"], Resumed(
            Answer("/usage", "reading the allowance", SystemPlace.AnswerHead, transient: true),
            Answer("/usage", "40% left", SystemPlace.AnswerRow),
            Answer("/usage", "reading the allowance", SystemPlace.AnswerHead, transient: true),
            Answer("/usage", "39% left", SystemPlace.AnswerRow)));
    }

    [Fact]
    public void A_block_that_saved_nothing_leaves_the_next_one_alone()
    {
        Assert.Equal(["> /effort high", "AnswerHead effort: high"], Resumed(
            Answer("/usage", "reading the allowance", SystemPlace.AnswerHead, transient: true),
            Answer("/effort high", "effort: high", SystemPlace.AnswerHead)));
    }

    [Fact]
    public void A_notice_with_spans_keeps_the_notices_hang_and_its_copy()
    {
        var item = new SystemLineItem("someone/tools, 0 of 12 installed", null)
        {
            Spans = [new("someone/tools", SystemInk.Bright), new(", 0 of 12 installed", SystemInk.Dim)],
        };
        Assert.Equal(["⟆ someone/tools, 0 of 12", "  installed"], Rows(item, 26));
        var plain = new SystemLineItem(item.Text, null);
        Assert.Equal(Rows(plain, 26), Rows(item, 26));
        Assert.Equal(plain.RowWraps(26, T, GlyphSet.Unicode), item.RowWraps(26, T, GlyphSet.Unicode));
        Assert.Equal(Rows(plain, 3), Rows(item, 3));
        Assert.Contains(T.Paint("someone/tools", Theme.Bright, bold: true), item.Render(26, T, GlyphSet.Unicode)[0]);
    }
}
