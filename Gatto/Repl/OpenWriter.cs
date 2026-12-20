using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gatto.Repl;

//whether a program still has a letter open for writing. on Windows the read is refused then, and Linux has to be asked
internal static class OpenWriter
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    //the kernel grants a read lease only on a file nobody has open for writing. a disk without leases falls back to a file left alone for a moment
    internal static bool Holds(SafeFileHandle file, string path)
    {
        if (!OperatingSystem.IsLinux()) return false;
        //a writer that comes while the lease stands raises a signal, and the default one would end gatto
        _ = fcntl(file, SetSig, SigUrg);
        if (fcntl(file, SetLease, ReadLease) == 0)
        {
            _ = fcntl(file, SetLease, NoLease);
            return false;
        }
        return Marshal.GetLastPInvokeError() == Eagain || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Quiet;
    }

    private const int SetSig = 10, SetLease = 1024, ReadLease = 0, NoLease = 2, SigUrg = 23, Eagain = 11;

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(SafeFileHandle fd, int cmd, int arg);
}
