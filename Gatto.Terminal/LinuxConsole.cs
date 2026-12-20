using System.Runtime.InteropServices;

namespace Gatto.Terminal;

//the Linux console behind the same three seams as the Windows one: raw bytes off stdin become input records, and the input mode is termios plus mouse reports
public sealed class LinuxConsole : IConsoleInputReader, IConsoleInputWriter, IConsoleModeControl
{
    //one per process, since the reader, the mode and the watchdog's writer share a terminal
    public static LinuxConsole Shared => Instance.Value;
    private static readonly Lazy<LinuxConsole> Instance = new(() => new LinuxConsole());

    internal const string MouseOn = "\x1b[?1002h\x1b[?1003h\x1b[?1006h";
    internal const string MouseOff = "\x1b[?1006l\x1b[?1003l\x1b[?1002l";

    private const int Stdin = 0;
    private const int EscWaitMs = 25;       //a terminal writes a sequence whole, so a short silence after esc means the key
    private const int RawCheckMs = 500;     //how soon the raw mode comes back when a child process put the terminal in order
    private const uint Resting = ConsoleInputMode.EnableProcessedInput | ConsoleInputMode.EnableQuickEdit;

    private readonly object _lock = new();
    private readonly Queue<INPUT_RECORD> _records = new();
    private readonly VtInputDecoder _decoder = new(() => Environment.TickCount64);
    private readonly byte[] _bytes = new byte[4096];
    private readonly int _wake = eventfd(0, EfdCloexec | EfdNonblock);
    private byte[]? _saved;   //the terminal as it was before raw mode, null while raw mode is off
    private PosixSignalRegistration[]? _ends;
    private bool _keysOnly;
    private bool _closed;

    private LinuxConsole() { }

    //for a session with no mouse capture: the keys come through here, Ctrl+C stays a signal, and .NET gives the terminal back at exit
    public LinuxConsole KeysOnly()
    {
        lock (_lock)
        {
            _keysOnly = true;
            LeaveCleanlyOnTerm();
        }
        return this;
    }

    //blocks outside the lock, because the editor's thread peeks while the pump waits here
    public int Read(INPUT_RECORD[] buf)
    {
        while (true)
        {
            lock (_lock)
            {
                KeepRaw();
                Fill();
                if (_records.Count > 0)
                {
                    var n = 0;
                    while (n < buf.Length && _records.TryDequeue(out var r)) buf[n++] = r;
                    return n;
                }
                if (_closed) return 0;
            }
            var fds = new[] { new PollFd { Fd = Stdin, Events = PollIn }, new PollFd { Fd = _wake, Events = PollIn } };
            if (poll(fds, 2, RawCheckMs) > 0 && fds[1].Revents != 0) _ = read(_wake, new byte[8], 8);
        }
    }

    public int Peek(INPUT_RECORD[] buf)
    {
        lock (_lock)
        {
            Fill();
            var n = 0;
            foreach (var r in _records)
            {
                if (n == buf.Length) break;
                buf[n++] = r;
            }
            //the bytes are off the terminal now, so a reader asleep in poll has to be told
            if (n > 0) Wake();
            return n;
        }
    }

    public bool Write(INPUT_RECORD record)
    {
        lock (_lock) _records.Enqueue(record);
        Wake();
        return true;
    }

    //the mode in the console's own bits, so the caller's save and restore work unchanged
    public uint Get()
    {
        lock (_lock) return _saved is null ? Resting : Resting | ConsoleInputMode.EnableMouseInput;
    }

    public void Set(uint mode)
    {
        lock (_lock)
        {
            var raw = (mode & ConsoleInputMode.EnableMouseInput) != 0;
            if (raw == (_saved is not null)) return;
            if (raw)
            {
                var t = new byte[TermiosRoom];
                if (tcgetattr(Stdin, t) != 0) return;
                _saved = t;
                LeaveCleanlyOnTerm();
                KeepRaw();
                Say(MouseOn);
            }
            else
            {
                Say(MouseOff);
                _ = tcsetattr(Stdin, TcsaFlush, _saved!);   //flush, so a last mouse report is not typed into the shell
                _saved = null;
            }
        }
    }

    //a kill or a hangup runs no exit hook in .NET 10, and the shell would inherit a raw terminal that types mouse reports. an ordinary exit runs the hooks that put it back
    private void LeaveCleanlyOnTerm() => _ends ??= [LeaveOn(PosixSignal.SIGTERM, 15), LeaveOn(PosixSignal.SIGHUP, 1)];

    private static PosixSignalRegistration LeaveOn(PosixSignal which, int number) => PosixSignalRegistration.Create(which, signal =>
    {
        signal.Cancel = true;
        ThreadPool.QueueUserWorkItem(_ => Environment.Exit(128 + number));
    });

    private static void Say(string s)
    {
        try { new ConsoleSurface().Write(s); }
        catch (Exception) { }   //a terminal that is gone needs no mode
    }

    //the runtime resets the terminal around a child that shares it, and Ctrl+C would then kill gatto instead of reaching it
    private void KeepRaw()
    {
        if (_saved is null && !_keysOnly) return;
        var cookedLocal = _saved is null ? CookedLocal & ~Isig : CookedLocal;
        var t = new byte[TermiosRoom];
        if (tcgetattr(Stdin, t) != 0) return;
        var (iflag, lflag) = (BitConverter.ToUInt32(t, IflagAt), BitConverter.ToUInt32(t, LflagAt));
        if ((iflag & CookedInput) == 0 && (lflag & cookedLocal) == 0) return;
        BitConverter.TryWriteBytes(t.AsSpan(IflagAt), iflag & ~CookedInput);
        BitConverter.TryWriteBytes(t.AsSpan(LflagAt), lflag & ~cookedLocal);
        t[CcAt + VTime] = 0;
        t[CcAt + VMin] = 1;
        _ = tcsetattr(Stdin, TcsaNow, t);
    }

    //takes every byte that is waiting without blocking, and settles a lone esc
    private void Fill()
    {
        while (!_closed && Ready(_decoder.Pending ? EscWaitMs : 0))
        {
            var n = (int)read(Stdin, _bytes, (nuint)_bytes.Length);
            if (n > 0) { _decoder.Feed(_bytes.AsSpan(0, n), _records); continue; }
            if (n < 0 && Marshal.GetLastPInvokeError() is Eintr or Eagain) return;
            _closed = true;   //end of input or a terminal that hung up
        }
        if (_decoder.Pending) _decoder.Flush(_records);
    }

    private static bool Ready(int timeoutMs)
    {
        var fds = new[] { new PollFd { Fd = Stdin, Events = PollIn } };
        return poll(fds, 1, timeoutMs) > 0;
    }

    private void Wake() => _ = write(_wake, BitConverter.GetBytes(1UL), 8);

    //the termios layout of linux on x64 and arm64: four 32-bit flag words, the line byte, then the control characters
    private const int TermiosRoom = 128, IflagAt = 0, LflagAt = 12, CcAt = 17, VTime = 5, VMin = 6;
    private const int TcsaNow = 0, TcsaFlush = 2;
    //the bits of BRKINT, ISTRIP, INLCR, IGNCR, ICRNL and IXON, then ISIG, ICANON, ECHO and IEXTEN
    private const uint CookedInput = 0x0002 | 0x0020 | 0x0040 | 0x0080 | 0x0100 | 0x0400;
    private const uint Isig = 0x0001;
    private const uint CookedLocal = Isig | 0x0002 | 0x0008 | 0x8000;
    private const short PollIn = 1;
    private const int EfdCloexec = 0x80000, EfdNonblock = 0x800, Eintr = 4, Eagain = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events; public short Revents; }

    [DllImport("libc", SetLastError = true)] private static extern int poll([In, Out] PollFd[] fds, nuint count, int timeoutMs);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, [Out] byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint initial, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int tcgetattr(int fd, [Out] byte[] termios);
    [DllImport("libc", SetLastError = true)] private static extern int tcsetattr(int fd, int actions, byte[] termios);
}
