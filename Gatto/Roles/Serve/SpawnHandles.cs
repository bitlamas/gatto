using System.Runtime.InteropServices;

namespace Gatto.Roles.Serve;

//windows hands a child every inheritable handle, so a detached engine would keep this gatto's stdout open and a reader of it would wait for the server to stop
internal static class SpawnHandles
{
    private const int StdOutput = -11;
    private const int StdError = -12;
    private const uint HandleFlagInherit = 1;

    //this gatto's stdout and stderr, the two ends a program reading gatto waits on
    internal static IReadOnlyList<nint> StdOutputs() =>
        OperatingSystem.IsWindows() ? [GetStdHandle(StdOutput), GetStdHandle(StdError)] : [];

    //each handle is uninheritable for the spawn alone and inheritable again after, so a later child that needs the console still gets it
    internal static T WithoutInheriting<T>(IReadOnlyList<nint> handles, Func<T> spawn)
    {
        if (!OperatingSystem.IsWindows()) return spawn();
        var cleared = new List<nint>();
        try
        {
            foreach (var handle in handles.Distinct())
                if (Inheritable(handle) && SetHandleInformation(handle, HandleFlagInherit, 0)) cleared.Add(handle);
            return spawn();
        }
        finally
        {
            foreach (var handle in cleared) SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit);
        }
    }

    //a closed terminal hangs up every process of its session, so on Linux the engine gets one of its own
    internal static void InOwnSession(System.Diagnostics.ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsLinux()) return;
        //a file that cannot run is left to Process.Start, which says so, where setsid would start and then die. the kernel is asked, since a disk can be mounted to allow no programs
        if (access(psi.FileName, MayRun) != 0) return;
        Gatto.Core.OwnSession.Wrap(psi);
    }

    //a null, invalid or console pseudo handle reads as not inheritable and is left as it is
    internal static bool Inheritable(nint handle) =>
        handle != 0 && handle != -1 && GetHandleInformation(handle, out var flags) && (flags & HandleFlagInherit) != 0;

    private const int MayRun = 1;

    [DllImport("libc")] private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetHandleInformation(nint handle, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
}
