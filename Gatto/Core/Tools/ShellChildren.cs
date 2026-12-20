using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Gatto.Core.Tools;

//the sessions of the Linux commands, ended when gatto is. each command has its own, so neither a closed window nor Ctrl+C reaches it
internal static class ShellChildren
{
    //the pid that leads each session, with when it started, since a pid is given out again once nothing holds it
    private static readonly ConcurrentDictionary<int, long?> Live = new();
    private static readonly Lazy<PosixSignalRegistration[]> Hooks = new(Hook);

    internal static void Add(Process child)
    {
        _ = Hooks.Value;
        //a shell that has ended can leave a job behind, so its session is forgotten only once it is empty
        var ended = Live.Keys.Where(pid => !Runs(pid)).ToList();
        if (ended.Count > 0)
        {
            var held = OwnSession.Members().Select(m => m.Session).ToHashSet();
            foreach (var pid in ended.Where(pid => !held.Contains(pid))) Live.TryRemove(pid, out _);
        }
        Live[child.Id] = ProcessStart.Ticks(child.Id);
    }

    internal static void EndAll()
    {
        foreach (var pid in Live.Keys) End(pid);
    }

    internal static void End(int pid)
    {
        if (Runs(pid))
        {
            try { using var shell = Process.GetProcessById(pid); shell.Kill(entireProcessTree: true); }
            catch (Exception) { }   //it ended in between
            OwnSession.End(pid);
        }
        //what a finished command left running goes too, as it would with a closed terminal, unless it was started to outlive one
        else if (ProcessStart.Ticks(pid) is null) OwnSession.End(pid, p => OwnSession.IgnoresHangup(p.ToString(CultureInfo.InvariantCulture)));
        Live.TryRemove(pid, out _);
    }

    //the shell gatto started under this pid, and not another process that was given the same number
    private static bool Runs(int pid) => Live.TryGetValue(pid, out var start) && start is not null && ProcessStart.Ticks(pid) == start;

    private static PosixSignalRegistration[] Hook()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EndAll();
        //a signal's default end runs no exit hook. the signal is not cancelled here, so gatto still ends by it. only the plain screen can judge a Ctrl+C, which also stops a turn
        var signals = OwnSession.IgnoresHangup("self") ? new[] { PosixSignal.SIGTERM } : [PosixSignal.SIGTERM, PosixSignal.SIGHUP];
        return [.. signals.Select(s => PosixSignalRegistration.Create(s, _ => EndAll()))];
    }
}
