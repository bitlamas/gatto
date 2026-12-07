namespace Gatto.Roles.Serve;

//what a serve run reports, one method per event, in facts rather than sentences. two events that read differently are two methods
public interface IServeListener
{
    //a start refused while a server this home owns is still alive
    void Refused(string model, int pid);

    //a detached start answered its health probe
    void Ready(string model, int port, int pid);

    //one detached poll went unanswered, with the time the poll measured
    void Loading(TimeSpan elapsed);

    //the detached poll ran out while the server was still coming up, and the child is left running with its record kept
    void StillLoading(string model, int pid);

    //a foreground start, where the child holds the terminal until it exits or the user stops it
    void ServingForeground(string model, int pid);

    //the foreground child went down on its own, with the code it ended on when the process gave one
    void Exited(string model, int? exitCode);

    //the user stopped a foreground child, reported before the kill is attempted
    void Stopping(string model, int pid);

    //a kill that failed, from either path, so the same failure is never worded two ways
    void KillFailed(int pid, string message);

    //the child died before it became ready, and an absent log is a different fact from an empty one (a foreground start writes none)
    void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent);

    //stop found no record, of the model it was asked about or of any model when it names none
    void NotServingOnStop(string? model);

    //the server this home owns is down and its record is gone, the same event as a foreground stop
    void Stopped(string model, int pid);

    //the same stop where the port still has a listener after the process went, so the next start on it would fail
    void StoppedPortHeld(string model, int pid, int port);

    //the pid is alive and belongs to something else now, so it is never killed and only the record goes
    void NotOurs(int pid, string processName);

    //stop found a record whose pid is gone
    void StaleOnStop(int pid, string model);

    //status found no record it could read
    void NotServingOnStatus();

    //status found these servers, laid out to the width the caller measured
    void Servers(IReadOnlyList<ServerRow> rows, int width);

    //a dead server under the table: the code when a foreground start saw it end, and the log tail only for a detached run, which owns its log
    void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail);

    //a record that does not parse, named by its file, and whether a stop deleted it
    void Unreadable(string file, bool cleaned);

    //the model's rolling log could not be created, and the server is unaffected
    void PumpFault(string model, ServeLogFault fault);

    //the engine's log named a card other than the profile's, and the server was stopped before its weights loaded
    void WrongDevice(string model, int pid, string wanted, string got, string index);

    //the engine's listing answered and holds no card of the profile's name, so nothing was started. the names it does list and the profile's file go with it
    void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile);

    //the profile names a card and no engine line said which was taken, so nothing was checked and nothing stopped
    void DeviceUnread(string model, string wanted, bool foreground);

    //the start's record would not write after its retries, so the server it spawned was stopped rather than left where no stop finds it
    void RecordNotWritten(string model);

    //the profile's port was held by another server or another program, so the start took the first free port above it
    void PortMoved(string model, int wanted, int took);

    //the port the start had to take is held, so nothing was started
    void PortHeld(string model, int port);

    //another start held the home's start lock past its wait, so nothing was started
    void StartBusy(string model);
}

//one server in the status table. up answers its health read, loading is live and does not, dead is every other record
public sealed record ServerRow(string Model, string? Device, int Port, int Pid, ServerState State);

public enum ServerState { Up, Loading, Dead }

//what went wrong with the rolling log, a fact that the layer which paints it turns into a sentence
public enum ServeLogFault
{
    NotOpened,
}

//a listener for a caller that reads an outcome and prints nothing, kept in this layer because callers on both sides need it
public sealed class NullServeListener : IServeListener
{
    public static readonly IServeListener Instance = new NullServeListener();

    public void Refused(string model, int pid) { }
    public void Ready(string model, int port, int pid) { }
    public void Loading(TimeSpan elapsed) { }
    public void StillLoading(string model, int pid) { }
    public void ServingForeground(string model, int pid) { }
    public void Exited(string model, int? exitCode) { }
    public void Stopping(string model, int pid) { }
    public void KillFailed(int pid, string message) { }
    public void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent) { }
    public void NotServingOnStop(string? model) { }
    public void Stopped(string model, int pid) { }
    public void StoppedPortHeld(string model, int pid, int port) { }
    public void NotOurs(int pid, string processName) { }
    public void StaleOnStop(int pid, string model) { }
    public void NotServingOnStatus() { }
    public void Servers(IReadOnlyList<ServerRow> rows, int width) { }
    public void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail) { }
    public void Unreadable(string file, bool cleaned) { }
    public void PumpFault(string model, ServeLogFault fault) { }
    public void WrongDevice(string model, int pid, string wanted, string got, string index) { }
    public void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile) { }
    public void DeviceUnread(string model, string wanted, bool foreground) { }
    public void RecordNotWritten(string model) { }
    public void PortMoved(string model, int wanted, int took) { }
    public void PortHeld(string model, int port) { }
    public void StartBusy(string model) { }
}
