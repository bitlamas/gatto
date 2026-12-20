using Gatto.Repl.Render;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli;

//what a watched start hands the lines: how to draw the wait, how to take it down, and the size of what loads
internal sealed record StartWatch(Action<TimeSpan> Draw, Action Finish, string? Size = null);

//every word a serve run prints is composed here (the manager reports facts, this layer picks the words and inks)
internal sealed class ServeLines(CliSurface cli, GlyphSet glyphs, StartWatch? watch = null, string? elsewhere = null)   //elsewhere names a default endpoint gatto runs no server for
    : IServeListener
{
    //a committed row takes the live line down first (the live line ends with no newline, so the row would print over it)
    private void Row(params (string Text, CliInk Ink)[] parts)
    {
        watch?.Finish();
        cli.Row(parts);
    }

    private void Under(string text)
    {
        watch?.Finish();
        cli.Under(text);
    }

    //the one separator, dim with a space each side, used between facts and never inside a sentence
    private (string Text, CliInk Ink) Sep => (" " + glyphs.Dot + " ", CliInk.Dim);

    private static (string Text, CliInk Ink) Model(string id) => (id, CliInk.Model);

    private static (string Text, CliInk Ink) Machinery(string text) => (text, CliInk.Dim);

    private static (string Text, CliInk Ink) Happened(string text) => (text, CliInk.Plain);

    //a fact row states what is and ends bare, the sentence below it says what to do and keeps its full stop
    public void Refused(string model, int pid)
    {
        Row(Happened("already serving "), Model(model), Machinery($" (pid {pid})"));
        Row(Happened("stop it with "), CliSurface.Command($"gatto serve stop {model}"), Happened("."));
    }

    public void Ready(string model, int port, int pid) =>
        Row(Happened("serving "), Model(model), Sep,
            Machinery($"ready on http://127.0.0.1:{port} (pid {pid})"));

    //the poll measured this, drawn by the wait row rather than printed here
    public void Loading(TimeSpan elapsed) => watch?.Draw(elapsed);

    //gatto stopped waiting and the child kept going, so this line gives the same facts the ready line does
    public void StillLoading(string model, int pid)
    {
        //the size is why the wait is long, and the reader's only chance to see it once the poll gives up
        var tail = watch?.Size is { } size ? $", {size} (pid {pid})" : $" (pid {pid})";
        Row(Happened("left it loading "), Model(model), Machinery(tail));
        Row(Happened("check with "), CliSurface.Command("gatto serve status"), Happened("."));
    }

    //the Ctrl+C hint stays in the row (it ends this run, it isn't advice about a later one)
    public void ServingForeground(string model, int pid) =>
        Row(Happened("serving "), Model(model), Machinery($" (pid {pid})"), Sep,
            Happened("Ctrl+C to stop"));

    public void Exited(string model, int? exitCode) =>
        Row(Happened("llama-server exited" + (exitCode is int code ? $" with code {CodeWords(code)}" : "")), Sep,
            Model(model), Happened(" is no longer serving"));

    public void Stopping(string model, int pid) =>
        Row(Happened("stopping "), Model(model), Machinery($" (pid {pid}){glyphs.Ellipsis}"));

    //the one rendering for a kill that failed, it explains a failure so it keeps its full stops
    public void KillFailed(int pid, string message)
    {
        Row(Happened("couldn't stop "), Machinery($"pid {pid}"),
            Happened(": " + message.TrimEnd('.') + "."));
        if (Gatto.Core.OsWords.Say("", $"kill {pid}") is { Length: > 0 } kill)
            Row(Happened("stop it with "), CliSurface.Command(kill), Happened(", or as root if it belongs to another user."));
        else Row(Happened("stop it in Task Manager, or run "), CliSurface.Command("gatto"),
            Happened(" as administrator."));
    }

    //the died row is a fact and a pointer to the tail under it, kept apart so the start's json holds the fact alone
    private (string Text, CliInk Ink)[] DiedRow(bool pointer)
    {
        var fact = Happened("llama-server exited before it became ready");
        return pointer ? [fact, Sep, Machinery("last 10 log lines")] : [fact];
    }

    //the died row without its pointer, for a reader that gets no tail
    internal void DiedFact() => Row(DiedRow(pointer: false));

    public void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent)
    {
        Row(DiedRow(pointer: true));
        if (tail.Count > 0)
            foreach (var line in tail) Under(line);
        else if (logAbsent)
            Under("no log, and a foreground start writes none");
        else
            Under($"{model}.log was empty");
    }

    //the engine took another card, so the server was stopped before it loaded. the row states both names and ends bare, the sentence after it says what to do
    public void WrongDevice(string model, int pid, string wanted, string got, string index)
    {
        Row(Happened("llama-server took "), Model(got), Machinery($" ({index})"), Sep,
            Happened("stopped "), Model(model), Machinery($" (pid {pid})"));
        Row(Happened("the profile names "), Model(wanted));
        Row(Happened("the device order changes between starts; start it again, or check with "),
            CliSurface.Command("llama-server --list-devices"), Happened("."));
    }

    //the card is gone or was renamed and the listing cannot say which, so the rows state both sides and start nothing
    public void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile)
    {
        Row(Happened("not started "), Model(model), Sep, Happened("the engine lists no card named "), Model(TermText.Sanitize(wanted)));
        Row(listed.Count == 0
            ? [Happened("it lists no card")]
            : [Happened("it lists "), Machinery(string.Join(", ", listed.Select(TermText.Sanitize)))]);
        if (profile is not null) Row(Happened("the name is \"device\" in "), Machinery(TermText.Sanitize(profile)));
    }

    //nothing was checked and nothing stopped, so one row says so and names the card the profile means
    public void DeviceUnread(string model, string wanted, bool foreground) =>
        Row(Happened(foreground ? "device not checked, a foreground start writes no log" : $"device not read from {model}.log"), Sep,
            Machinery($"the profile names {wanted}"));

    //a server no stop could find was stopped, so the reason is a sentence and nothing is left running
    public void RecordNotWritten(string model) =>
        Row(Model(model), Happened("'s record could not be written, so "), Model(model), Happened(" was stopped."));

    //the port moved before the server started, so the row comes before the ready row and names both ports
    public void PortMoved(string model, int wanted, int took) =>
        Row(Happened($"port {wanted} in use"), Sep, Model(model), Happened($" on {took}"));

    public void PortHeld(string model, int port) =>
        Row(Happened($"port {port} in use"), Sep, Model(model), Happened(" not started"));

    //no screen quotes how long the start waited for the lock
    public void StartBusy(string model) =>
        Row(Happened("another gatto is starting a server"), Sep, Model(model), Happened(" not started"));

    public void NotServingOnStop(string? model) =>
        Row(model is null ? [Happened("not serving")] : [Happened("not serving "), Model(model)]);

    public void Stopped(string model, int pid) =>
        Row(Happened("stopped "), Model(model), Machinery($" (pid {pid})"));

    //the process is gone and something still listens, so the row says both and claims nothing about why
    public void StoppedPortHeld(string model, int pid, int port) =>
        Row(Happened("stopped "), Model(model), Machinery($" (pid {pid})"), Sep,
            Happened($"port {port} still in use"));

    //it explains what gatto did not do, so it is a sentence. the pid is left alone, it belongs to another program now
    public void NotOurs(int pid, string processName) =>
        Row(Machinery($"pid {pid}"), Happened(" is "), Model(processName),
            Happened(" now, not llama-server. gatto left it alone and cleared its record."));

    //another server may still run, so the row names the model it cleared and claims nothing about the machine
    public void StaleOnStop(int pid, string model) =>
        Row(Model(model), Sep, Machinery($"stale record (pid {pid} gone), cleaned up"));

    public void Unreadable(string file, bool cleaned) =>
        Row(Happened("unreadable record "), Machinery(file), Happened(cleaned ? ", cleaned up" : ""));

    //every cell is text, so an id keeps its underscores and stars, and the rows are plain so a pipe holds no escape byte
    public void Servers(IReadOnlyList<ServerRow> rows, int width)
    {
        watch?.Finish();
        var spec = new TableSpec(
            ["model", "card", "port", "pid", "state"],
            [.. Enumerable.Repeat(ColumnAlign.Left, 5)],
            [.. rows.Select(r => (IReadOnlyList<string>)[r.Model, r.Device ?? "", Num(r.Port), Num(r.Pid), StateWord(r.State)])]);
        foreach (var row in TableLayout.AlignedRows(spec, new Theme(TermCaps.Plain), width, literal: true))
            cli.Say(row.Text);
    }

    private static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string StateWord(ServerState state) => state switch
    {
        ServerState.Up => "up",
        ServerState.Loading => "loading",
        _ => "dead",
    };

    //the pick of a bare stop with several servers up, its rows in the records' order and a last row for all
    internal const string PickQuestion = "Stop which server?";

    internal const string PickAll = "all of them";

    internal const string PickFooter = "Esc to cancel, nothing is stopped";

    internal static string PickRow(RunningInfo server, GlyphSet glyphs) => $"{server.Model} {glyphs.Dot} port {server.Port}";

    public void NothingStopped() => Row(Happened("nothing stopped"));

    //a bare stop with no terminal cannot ask which, so the sentence names them and the flag that stops every one
    internal static string NeedsAModel(IReadOnlyList<string> ids) =>
        $"gatto serve stop needs a model when several are served: {HeldWords.Of(ids).Text}. gatto serve stop --all stops every one.";

    public void NotServingOnStatus()
    {
        //someone else's server, so gatto serve start is no remedy
        if (elsewhere is { } name)
        {
            Row(Happened("not serving"), Sep, Happened($"gatto runs no server for the default endpoint '{name}'"));
            return;
        }
        Row(Happened("not serving"));
        Row(Happened("run "), CliSurface.Command("gatto serve start [model]"),
            Happened(" to launch one."));
    }

    //the block follows the table and opens with the model, since the table above may show another server up. a log belongs only to a detached run
    public void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail)
    {
        var ended = exitCode is int code
            ? $" exited with code {CodeWords(code)}" + (LocalTime(exitedAt) is { } at ? $" at {at}" : "")
            : " stopped running, exit code unknown";
        Row(Model(model), Machinery($" (pid {pid})"), Happened(ended));
        if (tail is { Count: > 0 })
        {
            Row(Machinery($"last lines of {model}.log"));
            foreach (var line in tail) Under(line);
        }
        else if (tail is not null) Under($"{model}.log was empty");
        Row(Happened("start it again with "), CliSurface.Command($"gatto serve start {model}"), Happened("."));
    }

    //the session's line for a lost connection when the server gatto recorded for this port stopped running, null otherwise
    internal static string? GoneLine(ServeManager.DeadServer? dead, GlyphSet glyphs) =>
        dead is not { } d ? null
        : $"llama-server for {d.Model} is not running"
          + (d.ExitCode is int code ? $" (exited with code {CodeWords(code)})" : "")
          + $" {glyphs.Dot} gatto serve status for more info, and gatto serve start {d.Model} brings it back";

    //a Windows crash code reads as a large negative number, its hex form is the one a search finds
    internal static string CodeWords(int code) =>
        code < 0 ? $"{code} (0x{unchecked((uint)code):X8})" : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? LocalTime(string? utc) =>
        DateTimeOffset.TryParse(utc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : null;

    //the log fault leaves the server running, so the row says the server is fine or the reader goes looking for a fault
    public void PumpFault(string model, ServeLogFault fault) =>
        Row(Happened($"{model}.log could not be opened. the server is fine, and its start-up log is missing."));

    //the same events at exit, where nobody typed a stop, so the line has to say what happened to their server
    internal static class AtExit
    {
        //true marks a kill that failed, where the server still holds its memory, and the caller sends that line through the warning sink
        internal sealed record Line(InkedLine Words, bool WentWrong)
        {
            public string Text => Words.Text;
        }

        internal static Line? AfterStop(ServeManager.StopOutcome outcome, bool sessionHadServer, GlyphSet glyphs) =>
            outcome.Result switch
            {
                ServeManager.StopResult.Stopped when outcome.HeldPort is int port =>
                    new(InkedLine.Of(($"llama-server stopped and port {port} is still in use", CliInk.Plain)), true),
                ServeManager.StopResult.Stopped => new(Stopped(outcome.Model, glyphs), false),
                ServeManager.StopResult.KillFailed => new(InkedLine.Of((Failed(outcome.Pid, outcome.Error), CliInk.Plain)), true),
                //a session that never had a server hears nothing, a line on every exit stops being read
                _ => sessionHadServer ? new(InkedLine.Of((NothingClosed(outcome.Result), CliInk.Plain)), false) : null,
            };

        //a fact row that ends bare, and the model it names takes the identifier ink
        private static InkedLine Stopped(string? model, GlyphSet glyphs) =>
            model is null || model == ServeManager.UnknownModelId
                ? InkedLine.Of(("llama-server stopped", CliInk.Plain))
                : InkedLine.Of(("llama-server stopped", CliInk.Plain), ($" {glyphs.Dot} ", CliInk.Dim),
                    (TermText.Sanitize(model), CliInk.Model), (" unloaded", CliInk.Plain));

        //the reader did not type a stop, so a fresh gatto serve stop is the next thing to try
        private static string Failed(int? pid, string? error)
        {
            var reason = TermText.Sanitize(error ?? "no reason given").TrimEnd('.');
            return $"could not stop llama-server, pid {pid}: {reason}. Stop it with gatto serve stop, "
                + Gatto.Core.OsWords.Say("or end it in Task Manager.", $"or with kill {pid}.");
        }

        //each of the three outcomes needs its own sentence, one wording would fit the absent record and miss the other two
        private static string NothingClosed(ServeManager.StopResult result) => result switch
        {
            ServeManager.StopResult.Stale =>
                "gatto's server already stopped on its own.",
            ServeManager.StopResult.NotOurs =>
                "that pid isn't gatto's server anymore, so gatto is leaving it alone.",
            _ => "gatto won't close a server gatto didn't start.",
        };
    }
}
