using Gatto.Core.Client;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Tests;

//the /usage block row by row, every number the provider's and every word core's
public class UsageReportTests
{
    private static readonly GlyphSet G = GlyphSet.Unicode;
    private static readonly Theme Plain = new(TermCaps.Plain);
    private static readonly DateTimeOffset Read = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    private static UsageFigures Figures(IReadOnlyList<Allowance>? rows = null, DateTimeOffset? readAt = null, DateTimeOffset? responseAt = null,
        string? failure = null, decimal? cost = null, bool hasReader = true, bool local = false, string endpoint = "hosted") =>
        new(endpoint, rows ?? [], readAt, responseAt, failure, cost, hasReader, local);

    private static List<string> Visible(UsageFigures f, int width = 100) => [.. UsageReport.Rows(f, width, Plain, G).Select(r => r.Visible)];
    private static string Bar(int spent, int cells = 40) => string.Concat(Enumerable.Repeat(G.Block, spent)) + string.Concat(Enumerable.Repeat(G.Shade, cells - spent));
    private static readonly string Dot = " " + G.Dot + " ";
    private static readonly string Header = "  usage" + Dot + "hosted";

    private static Allowance Percent(string label, int? used, DateTimeOffset? reset = null) => new(label, AllowanceShape.Percent, UsedPercent: used, ResetAt: reset);
    private static Allowance Left(long? left, long? total = null) => new("max", AllowanceShape.Remaining, Remaining: left, Total: total);
    private static Allowance Spent(string label, long? used, long? total) => new(label, AllowanceShape.UsedOfTotal, Used: used, Total: total);

    //a week with a reset, a tier and a month without one
    private static UsageFigures Whole(decimal? cost = null) =>
        Figures([Percent("weekly", 42, Reset), new Allowance("Tier One", AllowanceShape.Label), Spent("month", 120, 1500)], readAt: Read, cost: cost);

    [Fact]
    public void Two_numbered_rows_and_a_label_draw_the_header_the_time_and_the_table() =>
        Assert.Equal([
            Header + Dot + "Tier One",
            "  read " + UsageReport.Clock(Read),
            "",
            "  weekly   " + Bar(17) + "   42% used      resets " + UsageReport.Clock(Reset),
            "",
            "  month    " + Bar(3) + "   120 of 1500",
        ], Visible(Whole()));

    [Fact]
    public void At_80_columns_the_bar_takes_what_is_left() =>
        Assert.Equal("  weekly   " + Bar(12, 29) + "   42% used      resets " + UsageReport.Clock(Reset), Visible(Whole(), 80)[3]);

    [Fact]
    public void A_blank_row_stands_between_two_limits_and_none_after_the_last() =>
        Assert.Equal(["", "5h", "", "week", "", "month"],
            Visible(Figures([Percent("5h", 86), Percent("week", 31), Spent("month", 120, 1500)], readAt: Read))[2..].Select(r => r.Trim().Split(' ')[0]));

    //a bar of what is spent beside a word for what is left would read backwards
    [Theory]
    [InlineData(40L)]
    [InlineData(null)]
    public void A_remaining_row_draws_no_bar(long? total) =>
        Assert.Equal("  max   18 left", Visible(Figures([Left(18, total)], readAt: Read))[^1]);

    [Fact]
    public void A_row_with_no_number_leaves_its_bar_cells_blank_beside_a_row_that_has_one() =>
        Assert.Equal("  week   " + new string(' ', 40) + "   -% used", Visible(Figures([Percent("5h", 86), Percent("week", null)], readAt: Read))[^1]);

    [Fact]
    public void A_lone_row_with_no_number_has_no_bar_column() =>
        Assert.Equal("  weekly   -% used   resets " + UsageReport.Clock(Reset), Visible(Figures([Percent("weekly", null, Reset)], readAt: Read))[^1]);

    [Fact]
    public void A_used_of_total_row_missing_a_number_draws_no_bar() =>
        Assert.Equal("  month   - of 1000", Visible(Figures([Spent("month", null, 1000)], readAt: Read))[^1]);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.004, 1)]
    [InlineData(0.5, 20)]
    [InlineData(0.999, 39)]
    [InlineData(1, 40)]
    [InlineData(1.7, 40)]
    [InlineData(-1, 0)]
    public void The_spent_cells_never_say_none_for_a_little_or_all_for_nearly_all(double share, int spent) =>
        Assert.Equal(spent, UsageReport.SpentCells(share, 40));

    public static TheoryData<Allowance, bool> Lows => new()
    {
        { Percent("5h", 86), true },
        { Spent("month", 900, 1000), true },
        { Left(5), true },
        { Percent("week", 31), false },
        { Percent("week", null), false },
        { Spent("month", long.MaxValue, long.MaxValue), true },
        { Spent("month", 1, long.MaxValue), false },
        { new Allowance("week", AllowanceShape.Percent, UsedPercent: 10, Remaining: 2), false },   //the row says 10% used, so that is what it is judged by
    };

    [Theory]
    [MemberData(nameof(Lows))]
    public void A_low_row_is_drawn_in_the_warn_ink(Allowance row, bool low)
    {
        var drawn = UsageReport.Rows(Figures([row], readAt: Read), 100, new Theme(new TermCaps(true, true)), G)[^1].Rendered;

        Assert.Equal(low, drawn.Contains(Ansi.Fg(Theme.Warn, true), StringComparison.Ordinal));
        Assert.Equal(!low, drawn.Contains(Ansi.Fg(Theme.Bright, true), StringComparison.Ordinal));   //the bar and the number take one ink
    }

    [Fact]
    public void A_failed_read_stands_over_the_last_good_rows() =>
        Assert.Equal([Header, "  read " + UsageReport.Clock(Read), "  last read failed: billing said no", "", "  max   18 left"],
            Visible(Figures([Left(18)], readAt: Read, failure: "billing said no")));

    [Fact]
    public void A_failed_first_read_says_both() =>
        Assert.Equal([Header, "  nothing read yet", "  last read failed: no route"], Visible(Figures(failure: "no route")));

    //the times are written out here, since every other row asks the clock itself
    [Fact]
    public void A_time_is_said_in_the_users_own_zone()
    {
        DateTimeOffset Elsewhere(int day, int hour, int minute)
        {
            var here = new DateTimeOffset(new DateTime(2026, 3, day, hour, minute, 0, DateTimeKind.Local));
            return here.ToOffset(here.Offset + TimeSpan.FromHours(here.Offset > TimeSpan.Zero ? -3 : 3));
        }
        var rows = Visible(Figures([Percent("week", 42, Elsewhere(9, 18, 30))], readAt: Elsewhere(4, 7, 5)));

        Assert.Equal("  read 2026-03-04 07:05", rows[1]);
        Assert.EndsWith("   resets 2026-03-09 18:30", rows[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_text_that_cleans_to_nothing_leaves_no_mark()
    {
        var mark = char.ConvertFromUtf32(0x202E);
        Assert.Equal(["  usage", "  read " + UsageReport.Clock(Read), "  last read failed"],
            Visible(Figures([new Allowance(mark, AllowanceShape.Label)], readAt: Read, failure: "", endpoint: mark)));
    }

    [Fact]
    public void In_plain_characters_the_block_holds_no_other() =>
        Assert.All(UsageReport.Rows(Figures([Percent("week", 42), new Allowance("Tier One", AllowanceShape.Label)], readAt: Read, failure: new string('x', 200)), 100, Plain, GlyphSet.Ascii),
            r => Assert.True(System.Text.Ascii.IsValid(r.Visible), r.Visible));

    [Fact]
    public void A_long_tier_stands_whole_in_the_header() =>
        Assert.Equal(Header + Dot + new string('t', 40), Visible(Figures([new Allowance(new string('t', 40), AllowanceShape.Label)], readAt: Read))[0]);

    [Fact]
    public void Nothing_read_and_no_failure_is_the_header_and_one_row() =>
        Assert.Equal([Header, "  nothing read yet"], Visible(Figures()));

    [Fact]
    public void A_per_response_reading_is_dated_by_its_arrival_until_the_reader_has_read()
    {
        Assert.Equal("  read " + UsageReport.Clock(Read), Visible(Figures([Left(18)], responseAt: Read))[1]);
        Assert.Equal("  read " + UsageReport.Clock(Read), Visible(Figures([Left(18)], readAt: Read, responseAt: Read.AddHours(-3)))[1]);
    }

    [Theory]
    [InlineData(false, "  reports no allowance")]
    [InlineData(true, "  local models have no allowance")]
    public void A_cost_and_no_reader_says_so_and_draws_the_cost(bool local, string source) =>
        Assert.Equal([Header, source, "", "  cost  $0.42 accounted by the provider"], Visible(Figures(cost: 0.4231m, hasReader: false, local: local)));

    [Fact]
    public void The_cost_row_stands_under_the_table_after_a_blank() =>
        Assert.Equal(["", "  cost  $0.50 accounted by the provider"], Visible(Whole(cost: 0.5m))[^2..]);

    [Fact]
    public void Rows_with_no_time_draw_no_source_row() =>
        Assert.Equal([Header, "", "  max   18 left"], Visible(Figures([Left(18)])));

    [Fact]
    public void A_header_with_no_endpoint_is_the_name_alone() =>
        Assert.Equal("  usage", Visible(Figures(endpoint: ""))[0]);

    [Fact]
    public void A_label_past_24_cells_is_cut_and_a_wide_one_is_measured_in_cells()
    {
        var cut = Visible(Figures([Percent(new string('a', 40), 42)], readAt: Read))[^1];
        Assert.StartsWith("  " + new string('a', 24 - UnicodeWidth.Of(G.Ellipsis)) + G.Ellipsis + "   " + G.Block, cut, StringComparison.Ordinal);

        var wide = Visible(Figures([Percent("週月", 42), Percent("week", 42)], readAt: Read))[^3..];
        Assert.Equal(["  週月   " + Bar(17) + "   42% used", "", "  week   " + Bar(17) + "   42% used"], wide);
    }

    [Fact]
    public void A_format_character_from_the_provider_is_dropped()
    {
        var mark = char.ConvertFromUtf32(0x202E);
        var rows = Visible(Figures([Percent("we" + mark + "ek", 42), new Allowance("ti" + mark + "er", AllowanceShape.Label)], readAt: Read, failure: "no" + mark + " route", endpoint: "hos" + mark + "ted"));

        Assert.DoesNotContain(rows, r => r.Contains(mark, StringComparison.Ordinal));
        Assert.Contains("  last read failed: no route", rows);
    }

    [Fact]
    public void Under_ten_cells_of_room_no_row_draws_a_bar()
    {
        Assert.Contains(Bar(4, 10), Visible(Whole(), 61)[3], StringComparison.Ordinal);
        Assert.DoesNotContain(Visible(Whole(), 60), r => r.Contains(G.Block, StringComparison.Ordinal) || r.Contains(G.Shade, StringComparison.Ordinal));
    }

    [Fact]
    public void A_narrow_window_cuts_the_reset_first()
    {
        var row = Visible(Whole(), 40)[3];

        Assert.Equal(40, UnicodeWidth.Of(row));
        Assert.StartsWith("  weekly   42% used      resets ", row, StringComparison.Ordinal);
        Assert.EndsWith(G.Ellipsis, row, StringComparison.Ordinal);
    }
}
