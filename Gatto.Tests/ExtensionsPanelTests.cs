using Gatto.Repl.Commands;
using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Tests;

//the extensions panel's rows with no loop: each extension state with its word, its names and its sentence
public class ExtensionsPanelTests
{
    private static ExtensionView View(string name, bool on = true, bool loaded = true, bool offAtLaunch = false, string? error = null,
        bool endpoint = false, string[]? tools = null, string[]? commands = null, string[]? endpoints = null) =>
        new(name, on, loaded, offAtLaunch, error, endpoint, tools ?? [], commands ?? [], endpoints ?? []);

    [Fact]
    public void An_on_source_wears_the_tick_and_names_its_groups_by_count()
    {
        var row = Assert.Single(ExtensionsPanel.Extensions([View("web_search", tools: ["web_search", "web_fetch"], commands: ["/card"], endpoints: ["lumo"])], GlyphSet.Unicode));

        Assert.Equal("web_search", row.Label);
        Assert.Equal("tools web_search, web_fetch · command /card · endpoint lumo", row.Description);
        Assert.Equal([" ", "✓"], row.Tail!.Select(t => t.Text));
        Assert.Equal(Theme.Ok, row.Tail![1].Ink);
        Assert.Null(row.Mark);
    }

    [Fact]
    public void An_off_source_says_off_dim_before_its_names_and_carries_no_tick()
    {
        var row = Assert.Single(ExtensionsPanel.Extensions([View("web_search", on: false, tools: ["web_search"])], GlyphSet.Ascii));

        Assert.Equal("off", row.Mark!.Text);
        Assert.Equal(Theme.Dim, row.Mark.Ink);
        Assert.Equal("tool web_search", row.Description);
        Assert.Equal([" ", " "], row.Tail!.Select(t => t.Text));   //the tick's cells kept blank, so the column after the names never moves
    }

    [Fact]
    public void A_failed_source_says_failed_in_the_warn_ink_and_its_sentence_is_the_error()
    {
        var view = View("broken", loaded: false, error: "line 1: ; expected");
        var row = Assert.Single(ExtensionsPanel.Extensions([view], GlyphSet.Unicode));

        Assert.Equal("failed", row.Mark!.Text);
        Assert.Equal(Theme.Warn, row.Mark.Ink);
        Assert.Null(row.Description);
        Assert.Equal([" ", " "], row.Tail!.Select(t => t.Text));
        Assert.Equal("line 1: ; expected", ExtensionsPanel.Sentence(view));
    }

    [Fact]
    public void The_endpoint_s_file_is_on_and_says_it_serves_the_session()
    {
        var view = View("lumo", endpoint: true, endpoints: ["lumo"]);
        var row = Assert.Single(ExtensionsPanel.Extensions([view], GlyphSet.Unicode));

        Assert.NotNull(row.Tail);
        Assert.Null(row.Mark);
        Assert.Equal(ExtensionsPanel.ServesEndpoint, ExtensionsPanel.Sentence(view));
    }

    //a source off at launch was never compiled, so on means the next launch and the row claims no tick and no failure
    [Fact]
    public void A_source_off_at_launch_turned_on_waits_for_the_next_launch()
    {
        var off = View("cards", on: false, loaded: false, offAtLaunch: true);
        var on = off with { On = true };

        Assert.Equal("off", ExtensionsPanel.Extensions([off], GlyphSet.Unicode)[0].Mark!.Text);
        Assert.Null(ExtensionsPanel.Sentence(off));
        var row = ExtensionsPanel.Extensions([on], GlyphSet.Unicode)[0];
        Assert.Null(row.Mark);
        Assert.Equal([" ", " "], row.Tail!.Select(t => t.Text));
        Assert.Equal(ExtensionsPanel.OnNextLaunch, ExtensionsPanel.Sentence(on));
    }

    [Fact]
    public void A_source_with_nothing_registered_shows_no_names()
    {
        Assert.Null(ExtensionsPanel.Extensions([View("undo")], GlyphSet.Unicode)[0].Description);
    }

    [Fact]
    public void The_plain_rows_are_one_line_per_source_with_its_state_and_names()
    {
        var lines = ExtensionsPanel.PlainLines(
            [View("cards", commands: ["/card"]), View("late", on: false, loaded: false, offAtLaunch: true), View("lumo", endpoint: true, endpoints: ["lumo"])],
            GlyphSet.Ascii);

        Assert.Equal(["cards  on   command /card", "late   off", "lumo   on   endpoint lumo  serves this session's endpoint"], lines);
    }

    [Fact]
    public void The_plain_rows_of_an_empty_home_say_so()
    {
        Assert.Equal([ExtensionsPanel.EmptyLine], ExtensionsPanel.PlainLines([], GlyphSet.Ascii));
    }

    [Theory]
    [InlineData("removed", "removed, off until gatto closes")]
    [InlineData("gone", "gone from disk, runs until gatto closes")]
    [InlineData("changed", "changed on disk, runs as launched until gatto closes")]
    [InlineData("added", "on at the next launch")]
    public void Each_flag_says_its_sentence(string flag, string sentence)
    {
        var v = View("cards") with
        {
            RemovedHere = flag == "removed", GoneFromDisk = flag == "gone", ChangedSinceLaunch = flag == "changed",
            AddedSinceLaunch = flag == "added", Loaded = flag != "added",
        };
        Assert.Equal(sentence, ExtensionsPanel.Sentence(v));
    }

    [Fact]
    public void A_gone_row_toggles_and_a_removed_row_does_not_and_wears_no_tick_or_mark()
    {
        Assert.True(ExtensionsPanel.Toggles(View("cards") with { GoneFromDisk = true }));
        var removed = View("cards", on: false) with { RemovedHere = true };
        Assert.False(ExtensionsPanel.Toggles(removed));
        var row = ExtensionsPanel.Extensions([removed], GlyphSet.Unicode)[0];
        Assert.Null(row.Mark);
        Assert.Equal([" ", " "], row.Tail!.Select(t => t.Text));
    }

    //an added row is on and not loaded, which is waiting for the next launch and never a failure
    [Fact]
    public void An_added_row_has_no_tick_no_failed_mark_and_waits_for_the_next_launch_only_while_on()
    {
        var added = View("later", loaded: false) with { AddedSinceLaunch = true };
        var row = ExtensionsPanel.Extensions([added], GlyphSet.Unicode)[0];
        Assert.Null(row.Mark);
        Assert.Equal([" ", " "], row.Tail!.Select(t => t.Text));
        Assert.Equal(ExtensionsPanel.OnNextLaunch, ExtensionsPanel.Sentence(added));
        Assert.Null(ExtensionsPanel.Sentence(added with { On = false }));
    }

    [Fact]
    public void The_origin_is_the_row_s_one_column()
    {
        Assert.Equal(["gatto"], ExtensionsPanel.Extensions([View("cards") with { Origin = "gatto" }], GlyphSet.Unicode)[0].Columns);
        Assert.Equal([""], ExtensionsPanel.Extensions([View("mine")], GlyphSet.Unicode)[0].Columns);
    }

    [Fact]
    public void AN_UNACCEPTED_ROW_DRAWS_ITS_WORD_AND_NO_TICK()
    {
        var unaccepted = View("late", loaded: false) with { Unaccepted = true };
        var offToo = View("dropped", on: false, loaded: false) with { Unaccepted = true };

        var rows = ExtensionsPanel.Extensions([unaccepted, offToo], GlyphSet.Unicode);

        Assert.Equal(ExtensionsPanel.NotAccepted, rows[0].Mark!.Text);
        Assert.Equal(Theme.Warn, rows[0].Mark!.Ink);
        Assert.DoesNotContain(rows[0].Tail!, t => t.Text == GlyphSet.Unicode.Ok);
        Assert.Equal("off", rows[1].Mark!.Text);
        var lines = ExtensionsPanel.PlainLines([unaccepted, offToo], GlyphSet.Unicode);
        Assert.StartsWith("late     " + ExtensionsPanel.NotAccepted, lines[0], StringComparison.Ordinal);
        Assert.StartsWith("dropped  off", lines[1], StringComparison.Ordinal);
    }
}