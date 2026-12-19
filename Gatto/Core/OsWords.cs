namespace Gatto.Core;

//the operating system as the prompt names it, read from the runtime so a port changes nothing here
public static class OsWords
{
    public static string Name() => Name(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(),
        System.Runtime.InteropServices.RuntimeInformation.OSDescription);

    //the three gatto names, and the runtime's own description for anything else
    internal static string Name(bool windows, bool linux, bool mac, string description) =>
        windows ? "Windows" : linux ? "Linux" : mac ? "macOS" : description;

    //wording only, never behaviour. the suite pins it to the Windows words its goldens hold, and a test of the Linux words sets it for itself
    internal static readonly AsyncLocal<bool?> SaysWindows = new();
    internal static bool DefaultSaysWindows { get; set; } = OperatingSystem.IsWindows();

    internal static string Say(string windows, string elsewhere) => SaysWindows.Value ?? DefaultSaysWindows ? windows : elsewhere;

    //the system as a sentence names it
    internal static string Os => Say("Windows", OperatingSystem.IsWindows() ? "Linux" : Name());

    //the server's file name as a sentence names it
    internal static string Server => Say("llama-server.exe", "llama-server");
}
