using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Gatto.Core.Sandbox;

//sockets with a name and no file, which no mount can hide. an X11 screen listens on one, and a command that reaches it can type into any window
[SupportedOSPlatform("linux")]
internal static class AbstractSockets
{
    private const int CreateRuleset = 444, RestrictSelf = 446, NoNewPrivileges = 38;   //the same numbers on every processor .NET runs on

    private const uint AskVersion = 1;

    //the first version of the kernel's Landlock that can shut them
    private const long FirstVersion = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct Ruleset { public ulong Files, Network, Scoped; }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Create(long number, in Ruleset rules, nuint size, uint flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Version(long number, nint none, nuint size, uint flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Restrict(long number, int rules, uint flags);

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Control(int option, nuint a, nuint b, nuint c, nuint d);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    //shuts the ones made outside, for this thread and every process it starts from here on. nothing takes it back, so the thread must do nothing else
    public static bool Shut()
    {
        if (Version(CreateRuleset, 0, 0, AskVersion) < FirstVersion) return false;
        var rules = new Ruleset { Scoped = 1 };
        var fd = (int)Create(CreateRuleset, rules, (nuint)Marshal.SizeOf<Ruleset>(), 0);
        if (fd < 0) return false;
        try { return Control(NoNewPrivileges, 1, 0, 0, 0) == 0 && Restrict(RestrictSelf, fd, 0) == 0; }
        finally { Close(fd); }
    }
}
