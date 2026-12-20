using System.Diagnostics;
using System.Globalization;

namespace Gatto.Core;

//when a process started, as a number two gattos read the same, so a reused pid is told from the process a file names
internal static class ProcessStart
{
    //null when the pid names no live process or its start can't be read
    public static long? Ticks(int pid)
    {
        if (OperatingSystem.IsLinux()) return LinuxTicks(pid);
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception) { return null; }
    }

    //field 22 of the stat line, in ticks since the boot, since StartTime differs a little on each read here. the name before it may hold brackets, so the count starts after the last one
    public static long? LinuxTicks(int pid)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine("/proc", pid.ToString(CultureInfo.InvariantCulture), "stat"));
            return long.TryParse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19], CultureInfo.InvariantCulture, out var ticks) ? ticks : null;
        }
        catch (Exception) { return null; }
    }
}
