using System.Text;
using Gatto.Terminal;

namespace Gatto.Terminal.Tests;

public class VtInputDecoderTests
{
    private long _now;
    private readonly VtInputDecoder _d;
    private readonly Queue<INPUT_RECORD> _q = new();

    public VtInputDecoderTests() => _d = new VtInputDecoder(() => _now);

    //the records go through the shared translator, so a test reads what the app reads
    private List<InputEvent> Events(string bytes, bool flush = true)
    {
        _d.Feed(Encoding.UTF8.GetBytes(bytes), _q);
        if (flush) _d.Flush(_q);
        return Taken();
    }

    private List<InputEvent> Taken()
    {
        var src = new ConsoleInputSource(new QueueReader(_q));
        var all = new List<InputEvent>();
        while (_q.Count > 0) all.Add(src.Read());
        return all;
    }

    private sealed class QueueReader(Queue<INPUT_RECORD> q) : IConsoleInputReader
    {
        public int Read(INPUT_RECORD[] buf) { buf[0] = q.Dequeue(); return 1; }
        public int Peek(INPUT_RECORD[] buf) => 0;
    }

    private ConsoleKeyInfo Key(string bytes) => Assert.IsType<KeyEvent>(Assert.Single(Events(bytes))).Key;

    [Theory]
    [InlineData("a", ConsoleKey.A, 'a', false, false, false)]
    [InlineData("A", ConsoleKey.A, 'A', true, false, false)]
    [InlineData("7", ConsoleKey.D7, '7', false, false, false)]
    [InlineData(" ", ConsoleKey.Spacebar, ' ', false, false, false)]
    [InlineData("\r", ConsoleKey.Enter, '\r', false, false, false)]
    [InlineData("\n", ConsoleKey.Enter, '\r', true, false, false)]
    [InlineData("\t", ConsoleKey.Tab, '\t', false, false, false)]
    [InlineData("\u007f", ConsoleKey.Backspace, '\b', false, false, false)]
    [InlineData("\u001b", ConsoleKey.Escape, '\u001b', false, false, false)]
    [InlineData("\u0003", ConsoleKey.C, '\u0003', false, false, true)]
    [InlineData("\u0012", ConsoleKey.R, '\u0012', false, false, true)]
    [InlineData("\u001bv", ConsoleKey.V, 'v', false, true, false)]
    [InlineData("\u001b[", ConsoleKey.None, '[', false, true, false)]
    [InlineData("\u001b[A", ConsoleKey.UpArrow, '\0', false, false, false)]
    [InlineData("\u001bOA", ConsoleKey.UpArrow, '\0', false, false, false)]
    [InlineData("\u001b[1;5B", ConsoleKey.DownArrow, '\0', false, false, true)]
    [InlineData("\u001b[1;2D", ConsoleKey.LeftArrow, '\0', true, false, false)]
    [InlineData("\u001b[Z", ConsoleKey.Tab, '\t', true, false, false)]
    [InlineData("\u001b[3~", ConsoleKey.Delete, '\0', false, false, false)]
    [InlineData("\u001b[5~", ConsoleKey.PageUp, '\0', false, false, false)]
    [InlineData("\u001b[H", ConsoleKey.Home, '\0', false, false, false)]
    [InlineData("\u001b[24~", ConsoleKey.F12, '\0', false, false, false)]
    [InlineData("\u001b[27;2;13~", ConsoleKey.Enter, '\r', true, false, false)]
    [InlineData("\u001b[13;2u", ConsoleKey.Enter, '\r', true, false, false)]
    [InlineData("\u001b[99;5u", ConsoleKey.C, '\u0003', false, false, true)]
    public void A_KEY_READS_AS_THE_WINDOWS_CONSOLE_GIVES_IT(string bytes, ConsoleKey key, char ch, bool shift, bool alt, bool ctrl) =>
        Assert.Equal(new ConsoleKeyInfo(ch, key, shift, alt, ctrl), Key(bytes));

    [Fact]
    public void TEXT_KEEPS_ACCENTS_AND_SURROGATE_PAIRS() =>
        Assert.Equal("ção 猫 😺", string.Concat(Events("ção 猫 😺").Select(e => ((KeyEvent)e).Key.KeyChar)));

    [Fact]
    public void A_SEQUENCE_CUT_AT_ANY_BYTE_STILL_READS_AS_ONE_KEY()
    {
        foreach (var b in "\u001b[1;5"u8.ToArray())
        {
            _d.Feed([b], _q);
            Assert.Empty(_q);
            Assert.True(_d.Pending);
        }
        Assert.Equal(ConsoleKey.UpArrow, Key("A").Key);
        Assert.False(_d.Pending);
    }

    //a long paste comes in full reads, and copying the rest again for each letter made it lag
    [Fact]
    public void A_FULL_READ_IS_DECODED_IN_PLACE_AND_ITS_CUT_TAIL_WAITS()
    {
        var read = Encoding.UTF8.GetBytes(new string('a', 4_091) + "\u001b[1;5");
        var before = GC.GetAllocatedBytesForCurrentThread();
        _d.Feed(read, _q);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(4_091, _q.Count);
        Assert.True(_d.Pending);
        _q.Clear();
        Assert.Equal(ConsoleKey.UpArrow, Key("A").Key);
    }

    [Fact]
    public void A_CUT_CHARACTER_WAITS_FOR_ITS_REST()
    {
        var cat = Encoding.UTF8.GetBytes("猫");
        _d.Feed(cat.AsSpan(0, 2), _q);
        Assert.Empty(_q);
        _d.Feed(cat.AsSpan(2), _q);
        Assert.Equal('猫', ((KeyEvent)Assert.Single(Taken())).Key.KeyChar);
    }

    [Theory]
    [InlineData("\u001b]11;rgb:1111/2222/3333\u0007")]
    [InlineData("\u001b]11;rgb:1111/2222/3333\u001b\\")]
    [InlineData("\u001b[?62;4c")]
    [InlineData("\u001b[I")]
    public void A_REPLY_FROM_THE_TERMINAL_IS_NEVER_TYPED(string bytes) => Assert.Equal('x', Key(bytes + "x").KeyChar);

    [Fact]
    public void TWO_ESCS_ARE_TWO_KEYS() =>
        Assert.Equal([ConsoleKey.Escape, ConsoleKey.Escape], Events("\u001b\u001b").Select(e => ((KeyEvent)e).Key.Key));

    [Fact]
    public void A_CLICK_IS_A_PRESS_AND_A_RELEASE_COUNTED_FROM_ZERO() => Assert.Equal(
        [
            new MouseEvent(9, 4, MouseKind.Press, MouseButton.Left, 0, 0),
            new MouseEvent(9, 4, MouseKind.Release, MouseButton.Left, 0, 0),
        ], Events("\u001b[<0;10;5M\u001b[<0;10;5m"));

    [Theory]
    [InlineData(1, MouseButton.Middle)]
    [InlineData(2, MouseButton.Right)]
    public void THE_OTHER_BUTTONS_KEEP_THEIR_NAMES(int code, MouseButton button) =>
        Assert.Equal(button, Assert.IsType<MouseEvent>(Assert.Single(Events($"\u001b[<{code};1;1M"))).Button);

    [Theory]
    [InlineData(64, 120)]
    [InlineData(65, -120)]
    public void THE_WHEEL_TURNS_ONE_NOTCH(int code, int delta)
    {
        var m = Assert.IsType<MouseEvent>(Assert.Single(Events($"\u001b[<{code};3;3M")));
        Assert.Equal((MouseKind.Wheel, delta), (m.Kind, m.WheelDelta));
    }

    [Fact]
    public void A_DRAG_MOVES_WITH_THE_BUTTON_HELD_AND_CARRIES_SHIFT()
    {
        var all = Events("\u001b[<4;1;1M\u001b[<36;2;1M\u001b[<4;2;1m").Cast<MouseEvent>().ToList();
        Assert.Equal([MouseKind.Press, MouseKind.Move, MouseKind.Release], all.Select(m => m.Kind));
        Assert.All(all, m => Assert.Equal(ConsoleModifiers.Shift, m.Modifiers));
    }

    [Fact]
    public void A_SECOND_PRESS_IN_TIME_IS_A_DOUBLE_CLICK_AND_A_LATE_ONE_IS_NOT()
    {
        const string click = "\u001b[<0;1;1M\u001b[<0;1;1m";
        int Clicks() => Events(click).Cast<MouseEvent>().First().Clicks;
        Assert.Equal(1, Clicks());
        _now += 200;
        Assert.Equal(2, Clicks());
        _now += 200;
        Assert.Equal(1, Clicks());
        _now += 900;
        Assert.Equal(1, Clicks());
    }
}
