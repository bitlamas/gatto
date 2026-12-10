using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli;

//the listener of a start asked for json: it prints nothing, and keeps the failure as ServeLines words it on a plain surface
internal sealed class JsonStartListener : IServeListener
{
    private readonly StringWriter _text = new();
    private readonly ServeLines _lines;

    //the unicode set always, so the object reads the same whatever console the home names
    public JsonStartListener() => _lines = new ServeLines(new CliSurface(_text, null, GlyphSet.Unicode), GlyphSet.Unicode);

    //the first row of the call that ended the start, null while none has
    public string? Error { get; private set; }

    //the first call is the cause, so a kill that fails after a wrong device does not replace it
    private void Ends(Action<ServeLines> say)
    {
        if (Error is not null) return;
        say(_lines);
        Error = _text.ToString().Split('\n')[0].TrimEnd('\r');
    }

    public void Refused(string model, int pid) => Ends(l => l.Refused(model, pid));
    public void KillFailed(int pid, string message) => Ends(l => l.KillFailed(pid, message));
    public void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent) => Ends(l => l.DiedFact());
    public void WrongDevice(string model, int pid, string wanted, string got, string index) => Ends(l => l.WrongDevice(model, pid, wanted, got, index));
    public void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile) => Ends(l => l.CardNotListed(model, wanted, listed, profile));
    public void RecordNotWritten(string model) => Ends(l => l.RecordNotWritten(model));
    public void PortHeld(string model, int port) => Ends(l => l.PortHeld(model, port));
    public void StartBusy(string model) => Ends(l => l.StartBusy(model));

    //a note on a start that goes on, and the pump's fault after the end, are not the failure
    public void Ready(string model, int port, int pid) { }
    public void Loading(TimeSpan elapsed) { }
    public void StillLoading(string model, int pid) { }
    public void PortMoved(string model, int wanted, int took) { }
    public void DeviceUnread(string model, string wanted, bool foreground) { }
    public void PumpFault(string model, ServeLogFault fault) { }
    public void ServingForeground(string model, int pid) { }
    public void Exited(string model, int? exitCode) { }
    public void Stopping(string model, int pid) { }
    public void NotServingOnStop(string? model) { }
    public void Stopped(string model, int pid) { }
    public void StoppedPortHeld(string model, int pid, int port) { }
    public void NotOurs(int pid, string processName) { }
    public void StaleOnStop(int pid, string model) { }
    public void NotServingOnStatus() { }
    public void Servers(IReadOnlyList<ServerRow> rows, int width) { }
    public void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail) { }
    public void Unreadable(string file, bool cleaned) { }
}
