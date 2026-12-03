using Gatto.Core.Session;
using Gatto.Repl.Input;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Terminal;
using Gatto.Terminal.Tests.Fakes;
using Xunit;

namespace Gatto.Tests.Render;

//a row of gatto's own: an answer hangs from the command above it, a notice opens with its mark, and the tone inks both
public sealed class SystemLineRenderTests
{
    private static readonly Theme T = new(new TermCaps(true, true));
    private static readonly GlyphSet U = GlyphSet.Unicode;

    private static string Plain(string row) => TermText.StripAnsiForWidth(row).TrimEnd();

    private static List<string> Shown(TranscriptModel m, int width = 80) =>
        [.. m.Items.SelectMany(i => i.Render(width, T, U)).Select(Plain)];

    private static SystemLineItem Row(string text, SystemTone tone = SystemTone.Plain, SystemPlace place = SystemPlace.Notice) =>
        new(text, null) { Tone = tone, Place = place, Command = place == SystemPlace.Notice ? null : "/x" };

    private static (StreamRenderer R, TranscriptModel Model) Wire()
    {
        var s = new VtScreenSurface(120, 30);
        var gate = new object();
        var model = new TranscriptModel("coder");
        var painter = new ChromePainter(s, T, gate, model, glyphs: U)
        {
            Frame = new InputFrame(s, T, "coder", new StatusInfo(@"C:\proj", "qwen", "coder", new CtxState(), @"C:\Users\x"), glyphs: U),
            RoleForTint = "coder",
        };
        painter.State.Composer = new EditorView(new List<string> { "" }, 0, 0);
        var renderer = new StreamRenderer(painter, s, T, "coder", new ChromeTicker(painter, gate), gate, model: model, glyphs: U);
        painter.AltScreen.Enter();
        painter.Repaint();
        return (renderer, model);
    }

    [Theory]
    [InlineData(SystemTone.Plain, SystemPlace.Notice, nameof(Theme.Accent), null)]
    [InlineData(SystemTone.Plain, SystemPlace.AnswerHead, nameof(Theme.Dim), null)]
    [InlineData(SystemTone.Dim, SystemPlace.AnswerHead, nameof(Theme.Dim), nameof(Theme.Dim))]
    [InlineData(SystemTone.Warn, SystemPlace.Notice, nameof(Theme.Warn), nameof(Theme.Warn))]
    [InlineData(SystemTone.Warn, SystemPlace.AnswerHead, nameof(Theme.Warn), nameof(Theme.Warn))]
    [InlineData(SystemTone.Fail, SystemPlace.Notice, nameof(Theme.Err), nameof(Theme.Err))]
    [InlineData(SystemTone.Fail, SystemPlace.AnswerHead, nameof(Theme.Err), nameof(Theme.Err))]
    public void THE_TONE_INKS_THE_MARK_AND_THE_TEXT(SystemTone tone, SystemPlace place, string mark, string? text)
    {
        static string Ink(string which, string s) => which switch
        {
            nameof(Theme.Accent) => T.Paint(s, Theme.Accent),
            nameof(Theme.Dim) => T.Paint(s, Theme.Dim),
            nameof(Theme.Warn) => T.Paint(s, Theme.Warn),
            _ => T.Paint(s, Theme.Err),
        };
        var lead = place == SystemPlace.Notice ? Ink(mark, "⟆") + " " : "  " + Ink(mark, "└") + " ";
        Assert.Equal(lead + (text is null ? "said" : Ink(text, "said")), Row("said", tone, place).Render(80, T, U).Single());
    }

    [Fact]
    public void A_WRAPPED_ANSWER_HANGS_FOUR_CELLS_IN_AND_A_COPY_DROPS_THEM()
    {
        var item = Row("one two three four", place: SystemPlace.AnswerHead);
        Assert.Equal(["  └ one two", "    three four"], item.Render(16, T, U).Select(Plain));
        Assert.Equal([new RowWrap(false, 0, 4), new RowWrap(true, 4)], item.RowWraps(16, T, U));
    }

    [Fact]
    public void A_LATER_ROW_OF_AN_ANSWER_DRAWS_NO_CORNER() =>
        Assert.Equal("    two", Plain(Row("two", place: SystemPlace.AnswerRow).Render(80, T, U).Single()));

    [Fact]
    public void THE_ASCII_SET_DRAWS_BOTH_MARKS_IN_ONE_CELL()
    {
        Assert.Equal("# said", Plain(Row("said").Render(80, T, GlyphSet.Ascii).Single()));
        Assert.Equal("  ` said", Plain(Row("said", place: SystemPlace.AnswerHead).Render(80, T, GlyphSet.Ascii).Single()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    public void A_NARROW_WINDOW_LOSES_NO_CHARACTER(int width)
    {
        foreach (var place in Enum.GetValues<SystemPlace>())
            Assert.Equal("abcdefghij", string.Concat(Row("abcdefghij", place: place).Render(width, T, U).Select(Plain)).Trim(' ', '└', '⟆').Replace(" ", ""));
    }

    [Fact]
    public void AN_ANSWER_IS_ONE_BLOCK_UNDER_ITS_COMMAND()
    {
        var (r, model) = Wire();
        r.CommitUser(["/effort"]);
        r.BeginTurn();
        r.CommitAnswer("one");
        r.CommitAnswer(new SystemLine("two", SystemTone.Fail));
        r.EndTurn();

        Assert.Equal(["❯ /effort", "  └ one", "    two"], Shown(model));
        Assert.Equal(SystemTone.Fail, ((SystemLineItem)model.Items[^1]).Tone);
        Assert.All(model.Items.OfType<SystemLineItem>(), i => Assert.Equal("/effort", i.Command));
    }

    //an aside keeps the mark of a notice and takes grey text, so it never reads as the model's words
    [Fact]
    public void AN_ASIDE_IS_A_NOTICE_IN_GREY()
    {
        var (r, model) = Wire();
        r.BeginTurn();
        ((Gatto.Core.Loop.ITurnObserver)r).OnAside("server hiccup, replied on retry 1/10");
        r.EndTurn();

        var row = model.Items.OfType<SystemLineItem>().Single();
        Assert.Equal((SystemTone.Dim, SystemPlace.Notice), (row.Tone, row.Place));
        Assert.Contains("⟆ server hiccup, replied on retry 1/10", Shown(model));
    }

    [Fact]
    public void NOTICES_STAND_TOGETHER_AND_APART_FROM_WHAT_IS_NOT_ONE()
    {
        var (r, model) = Wire();
        r.CommitUser(["/x"]);
        r.CommitAnswer("answered");
        r.CommitSystem("first");
        r.CommitSystem("second");
        Assert.Equal(["❯ /x", "  └ answered", "", "⟆ first", "⟆ second"], Shown(model));
    }

    [Fact]
    public void AN_ANSWER_WITH_NO_COMMAND_ABOVE_IT_IS_A_NOTICE()
    {
        var (r, model) = Wire();
        r.CommitAnswer("after a reset");
        Assert.Equal(["⟆ after a reset"], Shown(model));
        Assert.Null(((SystemLineItem)model.Items.Single()).Command);
    }

    [Fact]
    public void AN_ANSWER_AFTER_THE_MODEL_SPOKE_IS_A_NOTICE()
    {
        var (r, model) = Wire();
        r.CommitUser(["/x"]);
        r.BeginTurn();
        r.OnTextDelta("a reply\n");
        r.CommitAnswer("late");
        r.EndTurn();
        Assert.Equal("⟆ late", Shown(model)[^1]);
    }

    [Fact]
    public void AN_EMPTY_LINE_AND_CONTROL_BYTES_IN_AN_ANSWER_KEEP_ITS_SHAPE()
    {
        var (r, model) = Wire();
        r.CommitUser(["/x"]);
        r.CommitAnswer("a\x1b[2Kb");
        r.CommitAnswer("");
        r.CommitAnswer("c");
        Assert.Equal(["❯ /x", "  └ a[2Kb", "", "    c"], Shown(model));
    }

    private static TranscriptModel Reopened(TranscriptModel model, Conversation convo) =>
        TranscriptStore.Rebuild(TranscriptStore.BuildLines(model, convo), T, "coder", U).Model;

    [Fact]
    public void A_RESUME_DRAWS_THE_COMMAND_AND_ITS_ANSWER_AND_SAVES_THE_SAME_FILE()
    {
        var (r, model) = Wire();
        r.CommitUser(["/usage"]);
        r.CommitAnswer("one", SystemTone.Warn);
        r.CommitAnswer("two", SystemTone.Dim);
        r.CommitUser(["/usage"]);
        r.CommitAnswer("three", SystemTone.Fail);
        r.CommitSystem("news");

        var convo = new Conversation("sys");
        var file = TranscriptStore.BuildLines(model, convo);
        var (again, reopened) = TranscriptStore.Rebuild(file, T, "coder", U);

        Assert.Equal(Shown(model), Shown(reopened));
        Assert.Equal(["❯ /usage", "  └ one", "    two", "", "❯ /usage", "  └ three", "", "⟆ news"], Shown(reopened));
        Assert.Equal(file, TranscriptStore.BuildLines(reopened, again));
    }

    [Fact]
    public void A_ROW_WHOSE_HEAD_WAS_NEVER_SAVED_BECOMES_THE_HEAD()
    {
        var (r, model) = Wire();
        r.CommitUser(["/usage"]);
        r.CommitAnswer("reading", SystemTone.Dim, transient: true);
        r.CommitAnswer("30% used");
        Assert.Equal(["❯ /usage", "  └ 30% used"], Shown(Reopened(model, new Conversation("sys"))));
    }

    [Fact]
    public void A_PLAIN_NOTICE_WRITES_THE_TWO_FIELDS_ALONE()
    {
        var (r, model) = Wire();
        r.CommitSystem("news");
        Assert.Contains("""{"event":"system","text":"news"}""", TranscriptStore.BuildLines(model, new Conversation("sys")));
    }
}
