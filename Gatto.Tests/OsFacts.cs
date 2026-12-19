namespace Gatto.Tests;

//a test that speaks one system's shell or paths runs there and is skipped elsewhere, so a skip is counted and a failure means something.
//a Windows one that guards a command has a bash twin, in the class of the same name with Bash in it
internal static class OsFacts
{
    internal static string? Windows => OperatingSystem.IsWindows() ? null : "speaks PowerShell or Windows paths";
    internal static string? Linux => OperatingSystem.IsLinux() ? null : "speaks bash or Linux paths";
}

public sealed class WindowsFactAttribute : FactAttribute { public WindowsFactAttribute() => Skip = OsFacts.Windows; }
public sealed class WindowsTheoryAttribute : TheoryAttribute { public WindowsTheoryAttribute() => Skip = OsFacts.Windows; }
public sealed class LinuxFactAttribute : FactAttribute { public LinuxFactAttribute() => Skip = OsFacts.Linux; }
public sealed class LinuxTheoryAttribute : TheoryAttribute { public LinuxTheoryAttribute() => Skip = OsFacts.Linux; }

//a path a test only compares, written the Windows way and spelled for the system it runs on: C:\proj\a is /c/proj/a on Linux
internal static class OsPath
{
    internal static string Of(string windows) => OperatingSystem.IsWindows() ? windows
        : (windows.Length > 1 && windows[1] == ':' ? "/" + char.ToLowerInvariant(windows[0]) + windows[2..] : windows).Replace('\\', '/');
}
