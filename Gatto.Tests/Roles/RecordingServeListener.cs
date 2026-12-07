using Gatto.Roles.Serve;

namespace Gatto.Tests.Roles;

//what the manager reported, kept as facts. a test here pins the event, the sentences are the corpus's oracle
internal sealed class RecordingServeListener : IServeListener
{
    private readonly List<(string Name, object?[] Args)> _calls = [];

    public IReadOnlyList<string> Names => [.. _calls.Select(c => c.Name)];

    public bool Heard(string name) => _calls.Any(c => c.Name == name);

    //the arguments of the first call to name. it throws when the event never fired, so a test cannot read a fact out of an event that did not happen
    public object?[] Facts(string name) =>
        _calls.FirstOrDefault(c => c.Name == name).Args
            ?? throw new Xunit.Sdk.XunitException(
                $"no '{name}' was reported. what arrived: " + (Names.Count == 0 ? "nothing" : string.Join(", ", Names)));

    private void Add(string name, params object?[] args) => _calls.Add((name, args));

    public void Refused(string model, int pid) => Add(nameof(Refused), model, pid);
    public void Ready(string model, int port, int pid) => Add(nameof(Ready), model, port, pid);
    public void Loading(TimeSpan elapsed) => Add(nameof(Loading), elapsed);
    public void StillLoading(string model, int pid) => Add(nameof(StillLoading), model, pid);
    public void ServingForeground(string model, int pid) => Add(nameof(ServingForeground), model, pid);
    public void Exited(string model, int? exitCode) => Add(nameof(Exited), model, exitCode);
    public void Stopping(string model, int pid) => Add(nameof(Stopping), model, pid);
    public void KillFailed(int pid, string message) => Add(nameof(KillFailed), pid, message);

    public void DiedDuringLoad(string model, IReadOnlyList<string> tail, bool logAbsent) =>
        Add(nameof(DiedDuringLoad), model, tail, logAbsent);

    public void NotServingOnStop(string? model) => Add(nameof(NotServingOnStop), model);
    public void Stopped(string model, int pid) => Add(nameof(Stopped), model, pid);
    public void StoppedPortHeld(string model, int pid, int port) => Add(nameof(StoppedPortHeld), model, pid, port);
    public void NotOurs(int pid, string processName) => Add(nameof(NotOurs), pid, processName);
    public void StaleOnStop(int pid, string model) => Add(nameof(StaleOnStop), pid, model);
    public void NotServingOnStatus() => Add(nameof(NotServingOnStatus));

    public void DiedOnStatus(string model, int pid, int? exitCode, string? exitedAt, IReadOnlyList<string>? tail) =>
        Add(nameof(DiedOnStatus), model, pid, exitCode, exitedAt, tail);

    public void Servers(IReadOnlyList<ServerRow> rows, int width) => Add(nameof(Servers), rows, width);

    public void Unreadable(string file, bool cleaned) => Add(nameof(Unreadable), file, cleaned);

    public void PumpFault(string model, ServeLogFault fault) => Add(nameof(PumpFault), model, fault);

    public void WrongDevice(string model, int pid, string wanted, string got, string index) =>
        Add(nameof(WrongDevice), model, pid, wanted, got, index);

    public void CardNotListed(string model, string wanted, IReadOnlyList<string> listed, string? profile) => Add(nameof(CardNotListed), model, wanted, listed, profile!);

    public void DeviceUnread(string model, string wanted, bool foreground) => Add(nameof(DeviceUnread), model, wanted, foreground);

    public void RecordNotWritten(string model) => Add(nameof(RecordNotWritten), model);
    public void PortMoved(string model, int wanted, int took) => Add(nameof(PortMoved), model, wanted, took);
    public void PortHeld(string model, int port) => Add(nameof(PortHeld), model, port);
    public void StartBusy(string model) => Add(nameof(StartBusy), model);
}
