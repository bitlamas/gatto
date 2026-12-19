using System.Text;

namespace Gatto.Terminal;

//the one place that picks the console this OS has, so no caller names an OS
public static class ConsoleNatives
{
    public static IConsoleInputReader Reader() => OperatingSystem.IsLinux() ? LinuxConsole.Shared : new Win32ConsoleInputReader();
    //the source with mouse capture off. on Linux Console.ReadKey holds a lock that KeyAvailable waits for, so the editor would draw one key late
    public static IInputSource Keys() =>
        OperatingSystem.IsLinux() ? new ConsoleInputSource(LinuxConsole.Shared.KeysOnly()) : new KeyInputSource(new ConsoleKeySource());
    public static IConsoleInputWriter Writer() => OperatingSystem.IsLinux() ? LinuxConsole.Shared : new Win32ConsoleInputWriter();
    public static IConsoleModeControl ModeControl() => OperatingSystem.IsLinux() ? LinuxConsole.Shared : new Win32ConsoleModeControl();
    public static IClipboard Clipboard() => OperatingSystem.IsLinux() ? new OscClipboard(Console.Out) : new Win32Clipboard();
    public static IClipboardImageNative ClipboardImages() => OperatingSystem.IsLinux() ? new NoClipboardImages() : new Win32ClipboardImageNative();
}

//copies through the terminal itself (OSC 52), which needs no helper program and works over ssh. a terminal without it ignores the text
public sealed class OscClipboard(TextWriter terminal) : IClipboard
{
    public bool TrySet(string text)
    {
        try
        {
            terminal.Write("\x1b]52;c;" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\x07");
            terminal.Flush();
            return true;
        }
        catch (Exception) { return false; }
    }
}

//an OS with no reader here offers none, and the Linux one lives beside the paste since it starts a program
public sealed class NoClipboardImages : IClipboardImageNative
{
    public ClipboardImageKind Available() => ClipboardImageKind.None;
    public byte[]? ReadPng() => null;
    public IReadOnlyList<string> ReadFileDrop() => [];
}
