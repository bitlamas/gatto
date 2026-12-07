using Gatto.Repl;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;

namespace Gatto.Cli.Launch;

//how a start ended. already live is another start of the same model a moment before, and busy is another gatto holding the start
internal enum StartEnd { Started, AlreadyLive, Busy, Failed }

//starts a model's server and waits for it, reporting progress as it goes
internal static class ServerStart
{
    //this path starts nothing, it only waits for the named model's server of ours while it loads. the line's number is the elapsed time the ready poll measured
    internal static async Task<ServerReadiness?> AwaitOursLoadingAsync(
        ServeManager manager, string modelId, TimeSpan budget, LoadingLine row,
        Func<string, string?>? sizeOf, CancellationToken ct)
    {
        if (manager.Running(modelId) is not { } running) return null;

        //resolve the size from the recorded id so the last rung can show it, a null size would read as a failure to measure
        var shown = Gatto.Terminal.TermText.Sanitize(running.Model);
        var size = sizeOf?.Invoke(running.Model);
        return await manager.AwaitReadyAsync(running.Model, budget,
            elapsed => row.Draw(elapsed, shown, size), ct).ConfigureAwait(false);
    }

    //one clock spans the start and the wait, so the row's number never drops back to zero (the clock parameter is for a test). onPort is the port the start takes or fails
    public static async Task<StartEnd> StartAndWaitAsync(
        ServeManager manager, Model model, Action<string> say, CancellationToken ct,
        Gatto.Terminal.GlyphSet glyphs, LoadingLine? row = null, string? size = null,
        Func<TimeSpan>? clock = null, int? onPort = null,
        Action<string, int, int>? moved = null, bool attachIfLive = false)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var now = clock ?? (() => sw.Elapsed);
        //this capture owns no live line, so the take-down is a no-op, and the caller that owns a screen passes its own
        var watch = row is null ? null
            : new StartWatch(_ => row.Draw(now(), model.Id, size), () => { }, size);
        watch?.Draw(TimeSpan.Zero);
        Action<TimeSpan>? tick = watch is null ? null : watch.Draw;

        //capture the words plain, a failure replays them one row at a time through the warning sink
        var log = new StringWriter();
        var outcome = new Outcome(new ServeLines(new CliSurface(log, null, glyphs), glyphs, watch), moved);
        var live = false;
        if (await manager.StartAsync(model, outcome, ct, onPort: onPort).ConfigureAwait(false) != 0)
        {
            //another start of this model got there first, so the caller that attaches waits for it below and says nothing of the refusal
            live = outcome.Refused && attachIfLive;
            if (!live)
            {
                if (!outcome.Busy) say($"couldn't start the server for {model.Id}.");
                //one say per log line, so each line becomes its own warning row
                foreach (var said in log.ToString().Split('\n'))
                    if (said.TrimEnd('\r') is { } text && !string.IsNullOrWhiteSpace(text))
                        say(Gatto.Terminal.TermText.Sanitize(text));
                return outcome.Busy ? StartEnd.Busy : StartEnd.Failed;
            }
        }

        //the wait draws the same row the start drew, on the same clock, so a normal wait never goes through the warning sink
        var readiness = await manager.AwaitReadyAsync(
            model.Id, Gatto.Roles.Audition.AuditionRunner.ReadyBudget,
            tick ?? (_ => { }), ct).ConfigureAwait(false);

        switch (readiness)
        {
            case ServerReadiness.Died:
                //the process is gone, waiting longer can't help
                say($"the server for {model.Id} started and then exited.");
                return StartEnd.Failed;
            default:
                //still loading is not a failure, a big model on a small machine can outlast any budget and the row already said so
                return live ? StartEnd.AlreadyLive : StartEnd.Started;
        }
    }

    //passes every event of a start to the captured words and keeps what tells the ends apart. a moved port goes to its own sink, said as it happens and never replayed
    private sealed class Outcome(IServeListener inner, Action<string, int, int>? moved) : IServeListener
    {
        public bool Refused { get; private set; }
        public bool Busy { get; private set; }

        void IServeListener.Refused(string model, int pid) { Refused = true; inner.Refused(model, pid); }
        public void StartBusy(string model) { Busy = true; inner.StartBusy(model); }
        public void PortMoved(string model, int wanted, int took)
        {
            if (moved is null) inner.PortMoved(model, wanted, took);
            else moved(model, wanted, took);
        }
        public void Ready(string model, int port, int pid) => inner.Ready(model, port, pid);
        public void Loading(TimeSpan elapsed) => inner.Loading(elapsed);
        public void StillLoading(string model, int pid) => inner.StillLoading(model, pid);
        public void ServingForeground(string model, int pid) => inner.ServingForeground(model, pid);
        public void Exited(string model, int? exitCode) => inner.Exited(model, exitCode);
        public void Stopping(string model, int pid) => inner.Stopping(model, pid);
        public void KillFailed(int pid, string message) => inner.KillFailed(pid, message);
        public void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent) => inner.DiedDuringLoad(model, tail, logAbsent);
        public void NotServingOnStop(string? model) => inner.NotServingOnStop(model);
        public void Stopped(string model, int pid) => inner.Stopped(model, pid);
        public void StoppedPortHeld(string model, int pid, int port) => inner.StoppedPortHeld(model, pid, port);
        public void NotOurs(int pid, string processName) => inner.NotOurs(pid, processName);
        public void StaleOnStop(int pid, string model) => inner.StaleOnStop(pid, model);
        public void NotServingOnStatus() => inner.NotServingOnStatus();
        public void Servers(IReadOnlyList<ServerRow> rows, int width) => inner.Servers(rows, width);
        public void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail) =>
            inner.DiedOnStatus(model, pid, exitCode, exitedAt, tail);
        public void Unreadable(string file, bool cleaned) => inner.Unreadable(file, cleaned);
        public void PumpFault(string model, ServeLogFault fault) => inner.PumpFault(model, fault);
        public void WrongDevice(string model, int pid, string wanted, string got, string index) => inner.WrongDevice(model, pid, wanted, got, index);
        public void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile) => inner.CardNotListed(model, wanted, listed, profile);
        public void DeviceUnread(string model, string wanted, bool foreground) => inner.DeviceUnread(model, wanted, foreground);
        public void RecordNotWritten(string model) => inner.RecordNotWritten(model);
        public void PortHeld(string model, int port) => inner.PortHeld(model, port);
    }
}
