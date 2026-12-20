using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Gatto.Core.Tools;

//the Linux commands still running, ended when gatto is. each has its own session, so neither a closed window nor Ctrl+C reaches it
internal static class ShellChildren
{
    private static readonly ConcurrentDictionary<Process, byte> Live = new();
    private static readonly Lazy<PosixSignalRegistration[]> Hooks = new(Hook);

    internal static void Add(Process child)
    {
        _ = Hooks.Value;
        foreach (var old in Live.Keys)
            if (Over(old)) Live.TryRemove(old, out _);
        Live[child] = 0;
    }

    internal static void EndAll()
    {
        foreach (var child in Live.Keys)
        {
            try { child.Kill(entireProcessTree: true); }
            catch (Exception) { }   //it has ended, or its call is done with it
            Live.TryRemove(child, out _);
        }
    }

    private static PosixSignalRegistration[] Hook()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EndAll();
        //a signal's default end runs no exit hook. the signal is not cancelled here, so gatto still ends by it
        var signals = HangupIgnored() ? new[] { PosixSignal.SIGTERM } : [PosixSignal.SIGTERM, PosixSignal.SIGHUP];
        return [.. signals.Select(s => PosixSignalRegistration.Create(s, _ => EndAll()))];
    }

    //a gatto started under nohup outlives its window, and so do its commands
    internal static bool HangupIgnored()
    {
        try
        {
            var line = File.ReadLines("/proc/self/status").First(l => l.StartsWith("SigIgn:", StringComparison.Ordinal));
            return (ulong.Parse(line["SigIgn:".Length..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 1) != 0;
        }
        catch (Exception) { return false; }
    }

    private static bool Over(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }   //disposed by the call that ran it
    }
}
