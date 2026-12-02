using Gatto.Repl;
using Gatto.Repl.Input;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Terminal;
using Gatto.Terminal.Tests.Fakes;
using Xunit;

namespace Gatto.Tests.Render;

//a folded list under the mouse and the keys, through the real painter and renderer
public sealed class SystemListInputTests
{
    private static readonly Theme T = new(new TermCaps(true, true));

    //sixty rows of prose sit above the list, so a notch the window hands on has a transcript to scroll
    private static (ChromePainter P, VtScreenSurface S, SystemLineItem L) Committed(int n)
    {
        var s = new VtScreenSurface(100, 40);
        var gate = new object();
        var model = new TranscriptModel("coder");
        model.Append(new AssistantBlockItem(Enumerable.Range(0, 60).Select(i => $"prose {i}").ToArray(), "coder"));
        var p = new ChromePainter(s, T, gate, model, 1)
        {
            Frame = new InputFrame(s, T, "coder", new StatusInfo("proj", "qwen", "coder", new CtxState(), "home"), glyphs: GlyphSet.Unicode),
            RoleForTint = "coder",
        };
        p.State.Composer = new EditorView(new List<string> { "" }, 0, 0);
        var r = new StreamRenderer(p, s, T, "coder", new ChromeTicker(p, gate), gate, model: model, convoTail: () => null);
        p.AltScreen.Enter();
        model.Append(new UserEchoItem(["/extensions list"]));
        r.CommitAnswer(new SystemLine("someone/tools, 0 of " + n + " installed")
        {
            List = new([.. Enumerable.Range(1, n).Select(i => new SystemListRow(false, "ext" + i.ToString("00"), "", "text"))], "extension"),
        });
        p.Repaint();
        return (p, s, model.Items.OfType<SystemLineItem>().Single());
    }

    private static int RowOf(VtScreenSurface s, string needle)
    {
        var y = s.Viewport.ToList().FindIndex(v => v.Contains(needle, StringComparison.Ordinal));
        Assert.True(y >= 0, $"no row holds {needle}:\n{string.Join("\n", s.Viewport.Select(v => v.TrimEnd()))}");
        return y;
    }

    private static void Press(ChromePainter p, int x, int y)
    {
        p.Mouse.Handle(new MouseEvent(x, y, MouseKind.Press, MouseButton.Left, 0, 0), p.Width, p.ViewportRows());
        p.Mouse.Handle(new MouseEvent(x, y, MouseKind.Release, MouseButton.Left, 0, 0), p.Width, p.ViewportRows());
        p.Repaint();
    }

    private static void PressWords(ChromePainter p, VtScreenSurface s, string words)
    {
        var y = RowOf(s, words);
        Press(p, s.Viewport[y].IndexOf(words, StringComparison.Ordinal) + 2, y);
    }

    private static void Wheel(ChromePainter p, int y, int notches)
    {
        p.Mouse.Handle(new MouseEvent(10, y, MouseKind.Wheel, MouseButton.None, 120 * notches, 0), p.Width, p.ViewportRows());
        p.Repaint();
    }

    [Fact]
    public void Show_all_and_show_less_open_and_fold_the_list()
    {
        var (p, s, l) = Committed(12);
        Assert.True(l.Collapsed);
        PressWords(p, s, "show all");
        Assert.False(l.Collapsed);
        RowOf(s, "ext12");
        PressWords(p, s, "show less");
        Assert.True(l.Collapsed);
        Assert.DoesNotContain(s.Viewport, v => v.Contains("ext06", StringComparison.Ordinal));
    }

    [Fact]
    public void The_heading_toggles_and_a_row_does_not()
    {
        var (p, s, l) = Committed(12);
        Press(p, 10, RowOf(s, "ext02"));
        Assert.True(l.Collapsed);
        Press(p, 10, RowOf(s, "0 of 12 installed"));
        Assert.False(l.Collapsed);
    }

    [Fact]
    public void The_counts_of_the_footer_are_not_the_action()
    {
        var (p, s, l) = Committed(12);
        Press(p, 5, RowOf(s, "7 more"));
        Assert.True(l.Collapsed);
    }

    [Fact]
    public void The_focused_window_takes_the_wheel_and_hands_on_the_rest()
    {
        var (p, s, l) = Committed(12);
        Press(p, 10, RowOf(s, "ext02"));
        Wheel(p, RowOf(s, "ext02"), -3);
        Assert.Equal(3, l.Top);
        Wheel(p, RowOf(s, "ext05"), 1);
        Assert.Equal(2, l.Top);
        Wheel(p, RowOf(s, "ext05"), -30);
        Assert.Equal(7, l.Top);
    }

    [Fact]
    public void A_list_without_the_focus_leaves_the_wheel_to_the_transcript()
    {
        var (p, s, l) = Committed(12);
        Wheel(p, RowOf(s, "ext02"), 2);
        Assert.Equal(0, l.Top);
        Assert.True(p.Scroll.BottomOffset(p.Width, p.ViewportRows()) > 0);
    }

    [Fact]
    public void Opened_and_folded_again_it_starts_at_the_top()
    {
        var (p, s, l) = Committed(12);
        Press(p, 10, RowOf(s, "ext02"));
        Wheel(p, RowOf(s, "ext02"), -3);
        PressWords(p, s, "show all");
        PressWords(p, s, "show less");
        Assert.Equal(0, l.Top);
        RowOf(s, "ext01");
    }

    [Fact]
    public void The_keys_reach_the_list_and_open_it()
    {
        var (p, _, l) = Committed(12);
        p.Focus.Prev(p.Width, p.ViewportRows());
        Assert.Equal(p.Model.Items.ToList().IndexOf(l), p.Focus.Focused);
        p.Focus.ToggleFocused(p.Width, p.ViewportRows());
        Assert.False(l.Collapsed);
        p.Focus.ToggleFocused(p.Width, p.ViewportRows());
        Assert.True(l.Collapsed);
    }

    [Fact]
    public void A_list_of_five_is_no_focus_stop()
    {
        var (p, _, _) = Committed(5);
        p.Focus.Prev(p.Width, p.ViewportRows());
        Assert.Null(p.Focus.Focused);
    }

    [Fact]
    public void The_text_and_the_pieces_of_a_row_are_cleaned_the_same_way()
    {
        var bell = ((char)7).ToString();
        var model = new TranscriptModel("coder");
        var s = new VtScreenSurface(100, 40);
        var gate = new object();
        var p = new ChromePainter(s, T, gate, model, 1);
        var r = new StreamRenderer(p, s, T, "coder", new ChromeTicker(p, gate), gate, model: model, convoTail: () => null);
        r.CommitAnswer(new SystemLine("a" + bell + "b\tc") { Spans = [new("a" + bell, SystemInk.Bright), new("b\tc", SystemInk.Dim)] });
        var row = Assert.IsType<SystemLineItem>(Assert.Single(model.Items));
        Assert.Equal(row.Text, string.Concat(row.Spans!.Select(x => x.Text)));
        Assert.DoesNotContain(bell, row.Text, StringComparison.Ordinal);
    }
}
