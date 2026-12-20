using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Gatto.Terminal;

//turns the bytes a unix terminal sends into the records the Windows console gives, so everything above the reader is shared. pure, no terminal needed
public sealed class VtInputDecoder(Func<long> nowMs, int doubleClickMs = 500)
{
    private const byte Esc = 0x1b;
    //a string sequence that never ends must not swallow the session's typing
    private const int MaxSequence = 4096;

    private const uint AltState = 0x0002, CtrlState = 0x0008, ShiftState = 0x0010;
    private const uint MouseMoved = 0x0001, DoubleClick = 0x0002, MouseWheeled = 0x0004;

    private readonly List<byte> _buf = new();
    private uint _buttons;
    private (int X, int Y, uint Button, long At)? _lastPress;

    //true while the bytes held could be the start of something longer, a lone esc above all
    public bool Pending => _buf.Count > 0;

    public void Feed(ReadOnlySpan<byte> bytes, Queue<INPUT_RECORD> sink)
    {
        foreach (var b in bytes) _buf.Add(b);
        Drain(sink);
    }

    //no more bytes came in time, so what is held means what it says: esc is the key, and esc with a bracket is alt with a bracket
    public void Flush(Queue<INPUT_RECORD> sink)
    {
        if (_buf.Count == 0) return;
        if (_buf[0] != Esc) { _buf.Clear(); Char(new Rune(0xFFFD), 0, sink); return; }   //a cut utf-8 character
        if (_buf.Count == 1) Key(ConsoleKey.Escape, '\x1b', 0, sink);
        else if (_buf.Count == 2) Char(new Rune((char)_buf[1]), AltState, sink);
        _buf.Clear();   //a longer one is a broken sequence, and typing its tail would be worse than losing it
    }

    private void Drain(Queue<INPUT_RECORD> sink)
    {
        //read in place and dropped once at the end, or a long paste would be copied again for every letter
        var all = CollectionsMarshal.AsSpan(_buf);
        var at = 0;
        while (at < all.Length && Step(all[at..], sink) is > 0 and var used) at += used;
        _buf.RemoveRange(0, _buf.Count - at > MaxSequence ? _buf.Count : at);
    }

    //decodes one thing off the front and answers how many bytes it took, 0 when it needs more
    private int Step(ReadOnlySpan<byte> b, Queue<INPUT_RECORD> sink)
    {
        if (b[0] != Esc) return Text(b, 0, 0, sink);
        if (b.Length == 1) return 0;
        switch (b[1])
        {
            case (byte)'[': return Csi(b, sink);
            case (byte)'O':
                if (b.Length < 3) return 0;
                Final((char)b[2], 0, sink);
                return 3;
            //osc, dcs, apc, pm and sos are replies from the terminal and never typing
            case (byte)']' or (byte)'P' or (byte)'_' or (byte)'^' or (byte)'X':
                for (var i = 2; i < b.Length; i++)
                {
                    if (b[i] == 0x07) return i + 1;
                    if (b[i] == Esc && i + 1 < b.Length && b[i + 1] == '\\') return i + 2;
                }
                return 0;
            case Esc:   //esc pressed twice, the second may open a sequence of its own
                Key(ConsoleKey.Escape, '\x1b', 0, sink);
                return 1;
            default:
                var used = Text(b, 1, AltState, sink);
                return used == 0 ? 0 : used + 1;
        }
    }

    private static int Text(ReadOnlySpan<byte> b, int at, uint state, Queue<INPUT_RECORD> sink)
    {
        var status = Rune.DecodeFromUtf8(b[at..], out var rune, out var used);
        if (status == System.Buffers.OperationStatus.NeedMoreData) return 0;
        Char(rune, state, sink);
        return used;
    }

    private int Csi(ReadOnlySpan<byte> b, Queue<INPUT_RECORD> sink)
    {
        for (var i = 2; i < b.Length; i++)
        {
            if (b[i] is >= 0x20 and <= 0x3f) continue;
            if (b[i] is < 0x40 or > 0x7e) return i;   //a control byte cuts the sequence and is read on its own
            Sequence(Encoding.ASCII.GetString(b[2..i]), (char)b[i], sink);
            return i + 1;
        }
        return 0;
    }

    private void Sequence(string body, char final, Queue<INPUT_RECORD> sink)
    {
        if (body.StartsWith('<'))
        {
            if (final is 'M' or 'm') Mouse(Numbers(body[1..]), final == 'M', sink);
            return;
        }
        if (body.Length > 0 && body[0] is '?' or '>' or '=') return;   //a reply to a query

        var n = Numbers(body);
        var state = State(At(n, 1, 1));
        switch (final)
        {
            case '~' when At(n, 0, 0) == 27: CodePoint(At(n, 2, 0), state, sink); break;   //modifyOtherKeys, shift+enter in foot
            case '~': Tilde(At(n, 0, 0), state, sink); break;
            case 'u': CodePoint(At(n, 0, 0), state, sink); break;
            default: Final(final, state, sink); break;
        }
    }

    private static void Final(char c, uint state, Queue<INPUT_RECORD> sink)
    {
        ConsoleKey? key = c switch
        {
            'A' => ConsoleKey.UpArrow, 'B' => ConsoleKey.DownArrow, 'C' => ConsoleKey.RightArrow, 'D' => ConsoleKey.LeftArrow,
            'H' => ConsoleKey.Home, 'F' => ConsoleKey.End,
            'P' => ConsoleKey.F1, 'Q' => ConsoleKey.F2, 'R' => ConsoleKey.F3, 'S' => ConsoleKey.F4,
            _ => null,
        };
        if (key is { } k) Key(k, '\0', state, sink);
        else if (c == 'Z') Key(ConsoleKey.Tab, '\t', state | ShiftState, sink);
        else if (c == 'M') Key(ConsoleKey.Enter, '\r', state, sink);   //the keypad's enter in application mode
    }

    private static void Tilde(int code, uint state, Queue<INPUT_RECORD> sink)
    {
        ConsoleKey? key = code switch
        {
            1 or 7 => ConsoleKey.Home, 4 or 8 => ConsoleKey.End, 2 => ConsoleKey.Insert, 3 => ConsoleKey.Delete,
            5 => ConsoleKey.PageUp, 6 => ConsoleKey.PageDown,
            >= 11 and <= 15 => ConsoleKey.F1 + (code - 11),
            >= 17 and <= 21 => ConsoleKey.F6 + (code - 17),
            23 or 24 => ConsoleKey.F11 + (code - 23),
            _ => null,
        };
        if (key is { } k) Key(k, '\0', state, sink);
    }

    //a key named by its unshifted code point with the modifiers beside it
    private static void CodePoint(int code, uint state, Queue<INPUT_RECORD> sink)
    {
        if (!Rune.IsValid(code)) return;
        if ((state & ShiftState) != 0 && code is >= 'a' and <= 'z') code -= 32;
        if ((state & CtrlState) != 0 && char.IsAsciiLetter((char)code) && code < 128)
        {
            var upper = code & ~0x20;
            Key((ConsoleKey)upper, (char)(upper & 0x1f), state, sink);
            return;
        }
        Char(new Rune(code), state, sink);
    }

    private static void Char(Rune rune, uint state, Queue<INPUT_RECORD> sink)
    {
        var v = rune.Value;
        switch (v)
        {
            case 0x0d: Key(ConsoleKey.Enter, '\r', state, sink); return;
            case 0x0a: Key(ConsoleKey.Enter, '\r', state | ShiftState, sink); return;   //ctrl+j, the new line where a terminal can't send shift+enter
            case 0x09: Key(ConsoleKey.Tab, '\t', state, sink); return;
            case 0x7f: Key(ConsoleKey.Backspace, '\b', state, sink); return;
            case 0x08: Key(ConsoleKey.Backspace, '\b', state | CtrlState, sink); return;
            case 0x1b: Key(ConsoleKey.Escape, '\x1b', state, sink); return;
            case 0x00: Key(ConsoleKey.Spacebar, ' ', state | CtrlState, sink); return;
            case ' ': Key(ConsoleKey.Spacebar, ' ', state, sink); return;
            case <= 0x1a: Key((ConsoleKey)(v + 0x40), (char)v, state | CtrlState, sink); return;
            case < 0x20: Key(ConsoleKey.None, (char)v, state | CtrlState, sink); return;
        }
        var key = v switch
        {
            >= 'a' and <= 'z' => (ConsoleKey)(v - 32),
            >= 'A' and <= 'Z' or >= '0' and <= '9' => (ConsoleKey)v,
            _ => ConsoleKey.None,
        };
        if (v is >= 'A' and <= 'Z') state |= ShiftState;
        foreach (var unit in rune.ToString()) Key(key, unit, state, sink);   //a surrogate pair is two records, as on Windows
    }

    private static void Key(ConsoleKey key, char ch, uint state, Queue<INPUT_RECORD> sink) => sink.Enqueue(new INPUT_RECORD
    {
        EventType = NativeInput.EventKey,
        KeyEvent = new KEY_EVENT_RECORD
        {
            bKeyDown = 1, wRepeatCount = 1, wVirtualKeyCode = (ushort)key, UnicodeChar = ch, dwControlKeyState = state,
        },
    });

    //an sgr report: the button code, then the column and row counted from one
    private void Mouse(List<int> n, bool down, Queue<INPUT_RECORD> sink)
    {
        if (n.Count < 3) return;
        var code = n[0];
        var (x, y) = (n[1] - 1, n[2] - 1);
        if (x is < 0 or > short.MaxValue || y is < 0 or > short.MaxValue || code >= 128) return;
        uint state = 0, flags = 0;
        if ((code & 4) != 0) state |= ShiftState;
        if ((code & 8) != 0) state |= AltState;
        if ((code & 16) != 0) state |= CtrlState;
        //the console's bits put the right button ahead of the middle one
        uint button = (code & 3) switch { 0 => 0x1u, 1 => 0x4u, 2 => 0x2u, _ => 0u };
        uint buttons;
        if ((code & 64) != 0)
        {
            if ((code & 2) != 0) return;   //the horizontal wheel
            flags = MouseWheeled;
            buttons = unchecked((uint)(((code & 1) == 0 ? 120 : -120) << 16)) | _buttons;
        }
        else if ((code & 32) != 0)
        {
            flags = MouseMoved;
            buttons = _buttons = button;   //the report names the held button, so a release lost outside the window heals here
        }
        else
        {
            buttons = _buttons = down ? _buttons | button : _buttons & ~button;
            if (down)
            {
                var now = nowMs();
                if (_lastPress is { } p && p.X == x && p.Y == y && p.Button == button && now - p.At <= doubleClickMs)
                {
                    flags = DoubleClick;
                    _lastPress = null;   //a third press starts again, as the Windows console reports it
                }
                else _lastPress = (x, y, button, now);
            }
        }
        sink.Enqueue(new INPUT_RECORD
        {
            EventType = NativeInput.EventMouse,
            MouseEvent = new MOUSE_EVENT_RECORD
            {
                dwMousePosition = new COORD { X = (short)x, Y = (short)y },
                dwButtonState = buttons, dwControlKeyState = state, dwEventFlags = flags,
            },
        });
    }

    //the parameter is one more than the bits shift 1, alt 2, ctrl 4
    private static uint State(int parameter)
    {
        var bits = Math.Max(0, parameter - 1);
        return ((bits & 1) != 0 ? ShiftState : 0) | ((bits & 2) != 0 ? AltState : 0) | ((bits & 4) != 0 ? CtrlState : 0);
    }

    //a parameter may carry sub-parameters after a colon, and only the first one matters here
    private static List<int> Numbers(string body) =>
        body.Split(';').Select(p => int.TryParse(p.Split(':')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1).ToList();

    private static int At(List<int> n, int i, int missing) => i < n.Count && n[i] >= 0 ? n[i] : missing;
}
