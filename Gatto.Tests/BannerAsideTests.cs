using Gatto.Core;
using Gatto.Core.Memory;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Tests;

//the banner's passing note: its wording, where it stands on the row, and what a narrow window does with it
public class BannerAsideTests
{
    private static readonly Theme Plain = new(new TermCaps(true, true), ThemeMode.Dark);

    private static CommandEchoItem Banner(Aside? aside) =>
        new(["cat", "", "gatto · model · v1"], null) { Transient = true, Aside = aside };

    private static string Last(CommandEchoItem item, int width) =>
        TermText.StripAnsiForWidth(item.Render(width, Plain, GlyphSet.Unicode)[^1]);

    [Fact]
    public void the_wording_counts_the_facts_shown_against_every_fact()
    {
        Assert.Equal(new Aside("memory index: 22 of 49 facts shown", "memory: 22 of 49 facts"), MemoryIndex.Aside(22, 27));
        Assert.Null(MemoryIndex.Aside(49, 0));
    }

    [Fact]
    public void the_note_ends_at_the_right_edge_of_the_last_row_and_no_other_row_moves()
    {
        var item = Banner(MemoryIndex.Aside(22, 27));

        var rows = item.Render(80, Plain, GlyphSet.Unicode);

        Assert.Equal(["cat", ""], rows.Take(2));
        Assert.Equal("gatto · model · v1" + new string(' ', 80 - 18 - 34) + "memory index: 22 of 49 facts shown", Last(item, 80));
    }

    [Fact]
    public void a_window_too_narrow_for_the_note_takes_the_short_wording_and_then_none()
    {
        var item = Banner(MemoryIndex.Aside(22, 27));

        Assert.EndsWith("  memory index: 22 of 49 facts shown", Last(item, 54), StringComparison.Ordinal);
        Assert.Equal("gatto · model · v1" + new string(' ', 53 - 18 - 22) + "memory: 22 of 49 facts", Last(item, 53));
        Assert.Equal("gatto · model · v1  memory: 22 of 49 facts", Last(item, 42));
        Assert.Equal("gatto · model · v1", Last(item, 41));
    }

    [Fact]
    public void taking_the_note_away_leaves_the_row_as_it_was_drawn_before()
    {
        var item = Banner(MemoryIndex.Aside(22, 27));
        var rev = item.Rev;

        item.Aside = null;

        Assert.Equal("gatto · model · v1", Last(item, 80));
        Assert.True(item.Rev > rev);
    }

    [Fact]
    public void the_index_counts_the_facts_it_lists()
    {
        Assert.Equal(0, new MemoryIndex.LoadResult(null, 0).ShownLines);
        Assert.Equal(0, new MemoryIndex.LoadResult("", 3).ShownLines);
        Assert.Equal(2, new MemoryIndex.LoadResult("- a\n- b", 1).ShownLines);
    }
}
