using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Gatto.Core;

//a child in a session of its own has no terminal. it cannot ask a question nobody sees, take the keys typed to gatto, or be hung up with the window
internal static class OwnSession
{
    //setsid becomes the program, so the pid is the program's. false when this is Linux and the machine has no setsid
    internal static bool Wrap(ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsLinux()) return true;
        if (PathTool.Find("setsid") is not { } setsid) return false;
        psi.ArgumentList.Insert(0, psi.FileName);
        psi.FileName = setsid;
        return true;
    }

    private const int SigKill = 9;

    //a job left with & loses its parent when its shell ends, so no tree kill finds it. the session still holds it, and its number stays taken while anything in it runs
    internal static void End(int leader, Func<int, bool>? spared = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        //a process can fork between the listing and its own end, so the list is read until it comes back empty
        for (var pass = 0; pass < 20; pass++)
        {
            var left = Members().Where(m => m.Session == leader && spared?.Invoke(m.Pid) != true).ToList();
            if (left.Count == 0) return;
            foreach (var (pid, _) in left) _ = kill(pid, SigKill);
            Thread.Sleep(5);
        }
    }

    //every live process and its session, from the fields after the name in the stat line. a process that has ended and waits to be collected is left out
    internal static List<(int Pid, int Session)> Members()
    {
        var found = new List<(int, int)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ', 5);
                if (fields[0] is not ("Z" or "X")) found.Add((pid, int.Parse(fields[3], CultureInfo.InvariantCulture)));
            }
            catch (Exception) { }   //it ended while the list was read
        }
        return found;
    }

    //true for a process started under nohup, which asks to outlive its terminal
    internal static bool IgnoresHangup(string pid)
    {
        try
        {
            var line = File.ReadLines(Path.Combine("/proc", pid, "status")).First(l => l.StartsWith("SigIgn:", StringComparison.Ordinal));
            return (ulong.Parse(line["SigIgn:".Length..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 1) != 0;
        }
        catch (Exception) { return false; }
    }

    [DllImport("libc")] private static extern int kill(int pid, int signal);
}
