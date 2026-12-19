using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Roles.Models;

namespace Gatto.Roles.Serve;

//this layer reports through IServeListener and composes no sentence, since the wording belongs to the layer that paints it
public sealed class ServeManager
{
    //the smallest process surface the manager needs, faked in tests, and ProcessName is the kill guard's only proof a pid is still ours
    internal interface IServeProcess
    {
        int Pid { get; }
        bool HasExited { get; }
        string ProcessName { get; }
        void Kill();
        int? ExitCode => null;
        //the process's creation time as a windows file time, null when it cannot be read, so a recycled pid is told apart
        long? Created => null;
    }

    private readonly string _homePath;
    private readonly string _llamaServerPath;
    private readonly Func<ProcessStartInfo, IServeProcess> _spawn;
    private readonly Func<int, IServeProcess?> _lookup;   //a pid lookup, null when no such process exists
    private readonly HttpClient _http;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _pollTimeout;

    //the /props probe's own deadline, null for the probe's default, so a test can give a fake server room that the suite's load takes
    private readonly TimeSpan? _probeDeadline;

    //the backend name a card has right now, from the engine's path, the card's product name and the name the profile holds. null when the engine cannot say
    private readonly Func<string, string, string, string?> _deviceFor;

    //the product names the engine lists, asked only when the named card was not found. null when the listing gave no answer
    private readonly Func<string, IReadOnlyList<string>?> _cardsOf;

    //the listing is 1 short run of the engine, bounded so a hung binary cannot hold a start
    private static readonly TimeSpan DeviceListingDeadline = TimeSpan.FromSeconds(15);

    private static readonly string[] DeviceFlags = { "-dev", "--device" };
    private static readonly string[] BesideDeviceFlags = { "-devd", "--device-draft", "--spec-draft-device", "-mmdev", "--mmproj-device" };

    //each health read holds its own deadline, since a timeout on the client would bound every caller's read beneath its token
    private static readonly TimeSpan HealthReadDeadline = TimeSpan.FromSeconds(5);

    //one record per model under servers, so two servers never share a file
    private string ServersDir => Path.Combine(_homePath, "servers");

    private string RecordPath(string id) => Path.Combine(ServersDir, id + ".json");

    //the one place a model's server log path is composed, so every screen that names the file names the same one
    internal static string LogPathFor(string homePath, string modelId) =>
        Path.Combine(homePath, "servers", "logs", modelId + ".log");

    //the log the next detached spawn hands its server, set by the start for its own model
    internal string? SpawnLog { get; set; }

    //the rename over a record a reader holds open is refused by windows, so a write tries again, and a test replaces the waits
    private readonly Func<Func<bool>, bool> _retryRename;

    //one read of the ports something listens on, taken once per start
    private readonly Func<IReadOnlySet<int>> _listeners;

    //takes the home's start lock, null when another start holds it past the wait
    private readonly Func<string, IDisposable?> _takeLock;

    private string StartLock => Path.Combine(ServersDir, "start.lock");

    public ServeManager(string homePath, string llamaServerPath)
        : this(homePath, llamaServerPath, null)
    {
    }

    //the same manager with a replaced pid lookup, for driving a planted record, and it delegates the defaults to the main constructor
    internal ServeManager(string homePath, string llamaServerPath,
        Func<int, IServeProcess?>? lookup)
        : this(homePath, llamaServerPath, null, lookup,
               new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
               TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), portHeld: lookup is null ? ListenerOn : null,
               listeners: lookup is null ? ActiveListeners : null)
    {
    }

    //true while anything on this machine listens on the port, read from the system's own table so the check opens no socket
    private static bool ListenerOn(int port)
    {
        try { return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port); }
        catch (Exception) { return false; }
    }

    //every port something on this machine listens on, read once per start, so the choice of a port opens no socket
    private static IReadOnlySet<int> ActiveListeners()
    {
        try { return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet(); }
        catch (Exception) { return new HashSet<int>(); }
    }

    //the start lock waits the helper's bound, and a wait that runs out reads as busy rather than as a failure
    private static IDisposable? TakeLock(string path)
    {
        try { return HomeLock.Acquire(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    //whether a port still has a listener, asked after a kill. a manager built for a test answers no unless the test scripts it
    private readonly Func<int, bool> _portHeld;

    //a killed server takes a moment to let its port go, so the answer waits that long before it says held
    private readonly TimeSpan _portGrace;

    private bool HeldAfterKill(int port)
    {
        var sw = Stopwatch.StartNew();
        while (_portHeld(port))
        {
            if (sw.Elapsed >= _portGrace) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    internal ServeManager(
        string homePath, string llamaServerPath,
        Func<ProcessStartInfo, IServeProcess>? spawn,
        Func<int, IServeProcess?>? lookup,
        HttpClient http,
        TimeSpan pollInterval,
        TimeSpan pollTimeout,
        TimeSpan? probeDeadline = null,
        Func<string, string, string, string?>? deviceFor = null,
        Func<int, bool>? portHeld = null,
        TimeSpan? portGrace = null,
        Func<string, IReadOnlyList<string>?>? cardsOf = null,
        Func<Func<bool>, bool>? retryRename = null,
        Func<IReadOnlySet<int>>? listeners = null,
        Func<string, IDisposable?>? takeLock = null)
    {
        _retryRename = retryRename ?? (attempt => Retry(attempt, 3, TimeSpan.FromMilliseconds(100)));
        //a manager built for a test sees no listener unless the test scripts one, so no start moves off a port a server here holds
        _listeners = listeners ?? (() => new HashSet<int>());
        _takeLock = takeLock ?? TakeLock;
        //a scripted listing answers for the names too, and says the listing failed unless the test scripts them
        _cardsOf = cardsOf ?? (deviceFor is null
            ? exe => Gatto.Core.Acquire.LlamaServerProbe.DeviceNames(exe, DeviceListingDeadline)
            : _ => null);
        _portHeld = portHeld ?? (_ => false);
        _portGrace = portGrace ?? TimeSpan.FromSeconds(10);
        _deviceFor = deviceFor ?? ((exe, name, held) =>
            Gatto.Core.Acquire.LlamaServerProbe.DeviceNamed(exe, name, DeviceListingDeadline, held));
        _homePath = homePath;
        _llamaServerPath = llamaServerPath;
        _spawn = spawn ?? DefaultSpawn;
        _lookup = lookup ?? DefaultLookup;
        _http = http;
        _pollInterval = pollInterval;
        _pollTimeout = pollTimeout;
        _probeDeadline = probeDeadline;
    }

    //counts the refused starts, since the refusal fires before any spawn and a spawn count cannot tell an ask from no ask
    internal int RefusedStarts { get; private set; }

    //a start given onPort takes that port or reports it held, never another. each unanswered detached poll raises Loading with the elapsed time
    public async Task<int> StartAsync(Model model, IServeListener listener, CancellationToken ct,
        bool foreground = false, int? onPort = null)
    {
        //check the binary path before touching a record or spawning anything (a model's own llama_server wins over the global one)
        var overridden = !string.IsNullOrWhiteSpace(model.Profile.LlamaServer);
        var serverPath = overridden ? model.Profile.LlamaServer! : _llamaServerPath;
        if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
            throw new GattoConfigException(overridden
                ? $"model '{model.Id}' sets llama_server to '{serverPath}' which doesn't exist"
                : $"set llama_server in gatto.json to your {Gatto.Core.OsWords.Server} path");

        //refuse only when this model's own server is live, before the listing runs the engine. a stale or recycled record is overwritten
        if (LiveRecordOf(model.Id) is { } existing) return Refuse(existing, listener);

        var psi = new ProcessStartInfo
        {
            FileName = serverPath,
            UseShellExecute = false,
            //don't set CreateNoWindow for foreground, it denies the child a console outright unless output is redirected, and the prints would vanish silently
            RedirectStandardOutput = !foreground,
            RedirectStandardError = !foreground,
            CreateNoWindow = !foreground,
        };
        if (!foreground)
        {
            //read the detached pipes as UTF-8 without BOM, .NET's default decoding via the OEM codepage garbles the log. the setter throws when output isn't redirected
            var utf8 = new UTF8Encoding(false);
            psi.StandardOutputEncoding = utf8;
            psi.StandardErrorEncoding = utf8;
        }
        //keep the api_key out of argv, any process lister reads command lines. it goes through a file rewritten on each start so it can't go stale
        string? apiKeyFile = null;
        if (model.Profile.ApiKey is { Length: > 0 } apiKey)
        {
            apiKeyFile = Path.Combine(_homePath, "models", model.Id, "api-key.txt");
            SecretFile.Write(apiKeyFile, apiKey + Environment.NewLine);
        }

        var (argv, notListed) = await OnTheNamedCardAsync(model.Profile, serverPath, ServeArgs.Compose(model.Profile, apiKeyFile), ct).ConfigureAwait(false);
        if (notListed is not null)
        {
            //a card that is gone or renamed is never swapped for the one that took its index, in the foreground as in the background
            listener.CardNotListed(model.Id, model.Profile.Device!, notListed, model.ProfilePath);
            return 1;
        }
        //one start at a time per home, from the read of the records to the written record. a server that loads never holds the lock
        Directory.CreateDirectory(ServersDir);
        var held = _takeLock(StartLock);
        if (held is null)
        {
            listener.StartBusy(model.Id);
            return 1;
        }
        IServeProcess? proc = null;
        ServeState mine;
        try
        {
            using (held)
            {
                if (LiveRecordOf(model.Id) is { } raced) return Refuse(raced, listener);
                if (PortFor(model, onPort, listener) is not int port) return 1;
                foreach (var arg in ServeArgs.AtPort(argv, port))
                    psi.ArgumentList.Add(arg);

                //the log folder exists before the spawn opens the model's log, and a fault from an earlier start on this manager is not this one's
                Directory.CreateDirectory(Path.Combine(ServersDir, "logs"));
                SpawnLog = LogPathFor(_homePath, model.Id);
                System.Threading.Volatile.Write(ref _logPumpFault, NoLogFault);
                proc = _spawn(psi);

                //write the record before the health poll, stop needs the pid of a child that never got ready. only a detached run writes a log
                mine = new ServeState(proc.Pid, model.Id, port,
                    DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), Logged: !foreground, Created: proc.Created);
                if (!WriteRecord(model.Id, mine))
                    return Unrecorded(model.Id, proc, listener);
            }

            return foreground
                ? await RunForegroundAsync(model, proc, mine, listener, ct).ConfigureAwait(false)
                : await RunDetachedAsync(model, proc, mine, listener, ct).ConfigureAwait(false);
        }
        finally
        {
            //report a log pump failure from this one finally, it covers every exit after the spawn on both paths (foreground has no pump)
            if (proc is not null) ReportLogPumpFault(model.Id, listener);
        }
    }

    private int Refuse(ServeState existing, IServeListener listener)
    {
        RefusedStarts++;
        listener.Refused(existing.Model, existing.Pid);
        return 1;
    }

    //this model's record while its server is live, else null
    private ServeState? LiveRecordOf(string id) =>
        ReadRecord(id)?.State is { } s && Classify(s).State == PidState.Ours ? s : null;

    //the asked port or nothing, else the profile's port or the first free one above it. a port is held by a live record or a listener
    private int? PortFor(Model model, int? onPort, IServeListener listener)
    {
        var held = new HashSet<int>(_listeners());
        foreach (var s in ReadRecords().Select(r => r.State).OfType<ServeState>())
            if (Classify(s).State == PidState.Ours) held.Add(s.Port);

        if (onPort is int asked)
        {
            if (!held.Contains(asked)) return asked;
            listener.PortHeld(model.Id, asked);
            return null;
        }
        var wanted = model.Profile.Port;
        for (var port = wanted; port <= 65535; port++)
        {
            if (held.Contains(port)) continue;
            if (port != wanted) listener.PortMoved(model.Id, wanted, port);
            return port;
        }
        listener.PortHeld(model.Id, wanted);
        return null;
    }

    //a server with no record is one no stop can find, so a record that would not write takes its server down with it
    private static int Unrecorded(string id, IServeProcess proc, IServeListener listener)
    {
        try { proc.Kill(); }
        catch (Exception ex)
        {
            listener.KillFailed(proc.Pid, ex.Message);
            return 1;
        }
        listener.RecordNotWritten(id);
        return 1;
    }

    //poll /health till it answers, the child dies, or we time out or get cancelled, leaving the server running and its record in place
    private async Task<int> RunDetachedAsync(Model model, IServeProcess proc, ServeState mine,
        IServeListener listener, CancellationToken ct)
    {
        var port = mine.Port;
        var sw = Stopwatch.StartNew();
        var deviceAnswered = false;
        while (sw.Elapsed < _pollTimeout)
        {
            if (proc.HasExited)
                return DiedDuringLoad(model.Id, mine, listener);

            if (DeviceGate(model, proc, mine, ref deviceAnswered, last: false, listener) is { } stopped) return stopped;

            //ctrl+c stops the wait but must never touch the child (a detached server stays up and the exit is 0)
            try
            {
                if (await HealthOkAsync(port, ct).ConfigureAwait(false))
                {
                    if (DeviceGate(model, proc, mine, ref deviceAnswered, last: true, listener) is { } late) return late;
                    RecordDevice(model.Id, mine);
                    listener.Ready(model.Id, port, proc.Pid);
                    return 0;
                }
                listener.Loading(sw.Elapsed);
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }

        if (proc.HasExited)
            return DiedDuringLoad(model.Id, mine, listener);

        if (DeviceGate(model, proc, mine, ref deviceAnswered, last: true, listener) is { } lateStop) return lateStop;

        //the server is still coming up. it keeps running and its record stays, the user checks with gatto serve status
        listener.StillLoading(model.Id, proc.Pid);
        return 0;
    }

    //the card the engine took goes into the start's own record once the server is ready, whether or not the profile names one
    private void RecordDevice(string id, ServeState mine)
    {
        if (DeviceLine(id) is not { } took) return;
        RewriteOwn(id, mine, s => s with { Device = took.Name.Trim() });
    }

    //the engine's device order moves between starts, so the product name is the pin and its backend name is read again here. no name, no device flag or a list of cards goes as written
    private async Task<(IReadOnlyList<string> Argv, IReadOnlyList<string>? NotListed)> OnTheNamedCardAsync(ModelProfile profile, string serverPath, IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (profile.Device is not { } named) return (argv, null);
        var at = -1;
        for (var i = 0; i + 1 < argv.Count; i++)
            if (DeviceFlags.Contains(argv[i])) at = i + 1;   //the engine takes the last one
        //none is the engine's word for no offload, a choice the name must not undo
        if (at < 0 || argv[at].Contains(',') || argv[at] == "none") return (argv, null);
        var held = argv[at];
        //off the caller's thread, so a loading row keeps its timer and a cancel is heard. an abandoned listing ends on its own deadline
        var now = await Task.Run(() => _deviceFor(serverPath, named, held), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
        if (now is null)
        {
            //no backend name is 2 different facts, a listing that failed and a listing without the card, and only the second stops the start
            var listed = await Task.Run(() => _cardsOf(serverPath), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
            return (argv, listed is not null && !listed.Contains(named.Trim(), StringComparer.Ordinal) ? listed : null);
        }
        if (now == held) return (argv, null);

        var moved = argv.ToList();
        moved[at] = now;
        //the draft model and the projector were pinned beside the main one, so each follows only when it sat on the same card
        for (var i = 0; i + 1 < moved.Count; i++)
            if (BesideDeviceFlags.Contains(moved[i]) && moved[i + 1] == held) moved[i + 1] = now;
        return (moved, null);
    }

    //the engine names the card it took in 1 log line before any weight moves, and a bracketed id follows the name, so a greedy name keeps its own parentheses
    private static readonly System.Text.RegularExpressions.Regex DeviceTaken =
        new(@"using device (?<dev>[A-Za-z]+\d+) \((?<name>.+)\) \(", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    //the first such line in the model's log, or null while there is none (no log, an unreadable one, or the engine has not written it yet)
    private (string Index, string Name)? DeviceLine(string id)
    {
        foreach (var line in TailLog(LogPathFor(_homePath, id), int.MaxValue))
        {
            var m = DeviceTaken.Match(line);
            if (m.Success) return (m.Groups["dev"].Value, m.Groups["name"].Value);
        }
        return null;
    }

    //compares the line with the card the profile names, once: null continues the poll, an exit code means the server was stopped
    private int? DeviceGate(Model model, IServeProcess proc, ServeState mine, ref bool answered, bool last, IServeListener listener)
    {
        if (answered || model.Profile.Device is not { } wanted) return null;
        if (DeviceLine(model.Id) is { } took)
        {
            answered = true;
            if (string.Equals(took.Name.Trim(), wanted.Trim(), StringComparison.Ordinal)) return null;
            listener.WrongDevice(model.Id, proc.Pid, wanted, took.Name, took.Index);
            try { proc.Kill(); }
            catch (Exception ex)
            {
                //the server is alive after a failed kill, so its record stays for stop to retry
                listener.KillFailed(proc.Pid, ex.Message);
                return 1;
            }
            CleanupRecord(model.Id, mine);
            return 1;
        }
        if (last)
        {
            answered = true;
            listener.DeviceUnread(model.Id, wanted, foreground: false);
        }
        return null;
    }

    //wait till one model's server answers at the port its record holds, start's exit 0 doesn't mean ready. no record or a gone server is a death
    public async Task<ServerReadiness> AwaitReadyAsync(
        string id, TimeSpan budget, Action<TimeSpan>? stillWaiting, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var record = ReadRecord(id)?.State;
            //check health first, an already-running server must return Ready even on a zero budget
            if (record is not null && await HealthOkAsync(record.Port, ct).ConfigureAwait(false)) return ServerReadiness.Ready;

            if (record is null || Classify(record).State != PidState.Ours) return ServerReadiness.Died;

            if (sw.Elapsed >= budget) return ServerReadiness.StillLoading;

            stillWaiting?.Invoke(sw.Elapsed);
            await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
        }
    }

    //the tail of one model's log, the server's own last words when a start goes wrong. an id that names no file reads as no lines
    internal IReadOnlyList<string> RecentLogLines(string id, int n) =>
        IsRecordId(id) ? TailLog(LogPathFor(_homePath, id), n) : Array.Empty<string>();

    //the child streams its own log, gatto blocks until it exits or ctrl+c (then stop the server and clean its record)
    private async Task<int> RunForegroundAsync(Model model, IServeProcess proc, ServeState mine, IServeListener listener,
        CancellationToken ct)
    {
        listener.ServingForeground(model.Id, proc.Pid);
        //no log in the foreground, so a named card cannot be checked and the row says so once
        if (model.Profile.Device is { } named) listener.DeviceUnread(model.Id, named, foreground: true);

        //set e.Cancel so gatto lives to stop the child cleanly and tidy its record (ctrl+c would otherwise kill both raw)
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; try { linked.Cancel(); } catch { } }; //the source may already be disposed when this fires
        Console.CancelKeyPress += onCancel;
        try
        {
            while (!proc.HasExited && !linked.IsCancellationRequested)
            {
                try { await Task.Delay(_pollInterval, linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { Console.CancelKeyPress -= onCancel; }

        if (proc.HasExited)
        {
            //it died by itself, its last output is already on screen here. the record stays with how it ended, for status and a session that loses it
            var exitCode = proc.ExitCode;
            RewriteOwn(model.Id, mine, s => s with
            {
                ExitCode = exitCode,
                ExitedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            });
            listener.Exited(model.Id, exitCode);
            return 1;
        }

        //we were asked to stop, so stop the server we started
        listener.Stopping(model.Id, proc.Pid);
        try { proc.Kill(); }
        catch (Exception ex)
        {
            listener.KillFailed(proc.Pid, ex.Message);
            CleanupRecord(model.Id, mine);
            return 1;
        }
        var port = ReadRecord(model.Id)?.State is { } own && own.Pid == proc.Pid ? own.Port : (int?)null;
        CleanupRecord(model.Id, mine);
        if (port is int held && HeldAfterKill(held)) listener.StoppedPortHeld(model.Id, proc.Pid, held);
        else listener.Stopped(model.Id, proc.Pid);
        return 0;
    }

    //no log file and an empty log are different facts. a foreground start writes no log on purpose, so report it as absent
    private int DiedDuringLoad(string id, ServeState mine, IServeListener listener)
    {
        var log = LogPathFor(_homePath, id);
        listener.DiedDuringLoad(id, TailLog(log, 10), logAbsent: !File.Exists(log));
        CleanupRecord(id, mine);
        return 1;
    }

    internal enum StopResult { Stopped, NotServing, Stale, NotOurs, KillFailed, Unreadable }

    //what a stop read and did
    internal sealed record StopOutcome(StopResult Result, string? Model, int? Pid, string? Error, int? HeldPort = null);

    //one model's server, its record matched by file name the way a model folder is matched, and no profile is loaded
    internal StopOutcome Stop(string id, IServeListener listener)
    {
        Gatto.Core.Models.ModelId.Validate(id);
        var records = ReadRecords();
        var target = records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal))
            ?? records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            listener.NotServingOnStop(id);
            return new StopOutcome(StopResult.NotServing, id, null, null);
        }
        return StopFile(target, listener);
    }

    //every record whose server is not live is cleared with its stale row, for the bare stop that acts on the live ones
    internal IReadOnlyList<StopOutcome> ClearDead(IServeListener listener) =>
        [.. ReadRecords()
            .Where(r => r.State is { } s && Classify(s).State != PidState.Ours)
            .Select(r => StopRecord(r.Id, r.State!, listener))];

    //every live server stopped and every other record cleared, one outcome each in the records' order
    internal IReadOnlyList<StopOutcome> StopAll(IServeListener listener)
    {
        var records = ReadRecords();
        if (records.Count == 0) listener.NotServingOnStop(null);
        return [.. records.Select(r => StopFile(r, listener))];
    }

    //a record that does not parse names no process, so its file goes and nothing is killed
    private StopOutcome StopFile(RecordFile file, IServeListener listener)
    {
        if (file.State is { } state) return StopRecord(file.Id, state, listener);
        TryDelete(RecordPath(file.Id));
        listener.Unreadable(file.Id + ".json", cleaned: true);
        return new StopOutcome(StopResult.Unreadable, file.Id, null, null);
    }

    private StopOutcome StopRecord(string id, ServeState state, IServeListener listener)
    {
        var (which, proc) = Classify(state);
        switch (which)
        {
            case PidState.Ours:
                try
                {
                    proc!.Kill();
                }
                catch (Exception ex)
                {
                    //the server may still be alive, leave its record so status and a retry find it
                    listener.KillFailed(state.Pid, ex.Message);
                    return new StopOutcome(StopResult.KillFailed, state.Model, state.Pid, ex.Message);
                }
                CleanupRecord(id, state);
                if (HeldAfterKill(state.Port))
                {
                    listener.StoppedPortHeld(state.Model, state.Pid, state.Port);
                    return new StopOutcome(StopResult.Stopped, state.Model, state.Pid, null, state.Port);
                }
                listener.Stopped(state.Model, state.Pid);
                return new StopOutcome(StopResult.Stopped, state.Model, state.Pid, null);

            case PidState.NotOurs:
                //the pid is alive but some other program owns it now, leave it running and drop our stale record
                CleanupRecord(id, state);
                listener.NotOurs(state.Pid, proc!.ProcessName);
                return new StopOutcome(StopResult.NotOurs, state.Model, state.Pid, null);

            default: //the pid is gone
                CleanupRecord(id, state);
                listener.StaleOnStop(state.Pid, state.Model);
                return new StopOutcome(StopResult.Stale, state.Model, state.Pid, null);
        }
    }

    //the human status: unreadable records first, then the table, then a block for each dead server. the machine-readable one is its own method below
    public async Task<int> StatusAsync(IServeListener listener, int width, CancellationToken ct)
    {
        var records = ReadRecords();
        foreach (var bad in records.Where(r => r.State is null)) listener.Unreadable(bad.Id + ".json", cleaned: false);
        var read = records.Where(r => r.State is not null).ToList();
        if (read.Count == 0)
        {
            listener.NotServingOnStatus();
            return 0;
        }

        //each health read holds its own deadline, so the reads of several servers run together
        var rows = await Task.WhenAll(read.Select(r => RowOf(r.State!, ct))).ConfigureAwait(false);
        listener.Servers(rows, width);
        for (var i = 0; i < read.Count; i++)
        {
            if (rows[i].State != ServerState.Dead) continue;
            var s = read[i].State!;
            listener.DiedOnStatus(s.Model, s.Pid, s.ExitCode, s.ExitedAt,
                s.Logged == true ? TailLog(LogPathFor(_homePath, read[i].Id), 10) : null);
        }
        return 0;
    }

    private async Task<ServerRow> RowOf(ServeState s, CancellationToken ct)
    {
        var state = Classify(s).State != PidState.Ours ? ServerState.Dead
            : await HealthOkAsync(s.Port, ct).ConfigureAwait(false) ? ServerState.Up : ServerState.Loading;
        return new ServerRow(s.Model, s.Device, s.Port, s.Pid, state);
    }

    //a parser reads these bytes, they're a contract, don't add anything above or around the object. an unreadable record is left out
    public async Task<int> StatusJsonAsync(TextWriter output, CancellationToken ct)
    {
        var read = ReadRecords().Select(r => r.State).OfType<ServeState>().ToList();
        var servers = await Task.WhenAll(read.Select(s => ElementOf(s, ct))).ConfigureAwait(false);
        output.WriteLine(ServeStatusJson.Build(servers));
        return 0;
    }

    //a dead or loading server has nothing to probe, so it keeps the id and the record's facts and nulls the rest
    private async Task<ServeStatusJson.Server> ElementOf(ServeState s, CancellationToken ct)
    {
        if (Classify(s).State != PidState.Ours)
            return new(null, s.Model, null, s.Port, s.Pid, s.Device, ServerState.Dead);
        if (!await HealthOkAsync(s.Port, ct).ConfigureAwait(false))
            return new(null, s.Model, null, s.Port, s.Pid, s.Device, ServerState.Loading);

        //load the model before the probe, its profile is the only source of the api_key the probe may need
        Model? model = null;
        try
        {
            model = Model.Load(Path.Combine(_homePath, "models"), s.Model);
        }
        catch (GattoConfigException)
        {
        }

        var loaded = await ServeProbe.ProbeAsync(
            _http, $"http://127.0.0.1:{s.Port}", ct, model?.Profile.ApiKey, _probeDeadline).ConfigureAwait(false);
        var matches = model is null ? null : Model.MatchesLoaded(model, loaded);
        return new(loaded, s.Model, matches, s.Port, s.Pid, s.Device, ServerState.Up);
    }
    //kill guard

    private enum PidState { Ours, NotOurs, Gone }

    //a record that holds how its server ended is gone, whatever process holds that pid now, so a stop can never kill its new owner
    private (PidState State, IServeProcess? Proc) Classify(ServeState s)
    {
        if (s.ExitedAt is not null) return (PidState.Gone, null);
        var found = Classify(s.Pid);
        //a pid the system handed to a newer process, or one whose creation time cannot be read, is never this record's server
        if (found.State != PidState.Gone && s.Created is long recorded && found.Proc!.Created != recorded)
            return (PidState.Gone, null);
        return found;
    }

    //every caller that might kill goes through here. only a live process named llama-server is ours, everything else is untouchable
    private (PidState State, IServeProcess? Proc) Classify(int pid)
    {
        var proc = _lookup(pid);
        if (proc is null || proc.HasExited)
            return (PidState.Gone, null);
        return proc.ProcessName.Contains("llama-server", StringComparison.OrdinalIgnoreCase)
            ? (PidState.Ours, proc)
            : (PidState.NotOurs, proc);
    }

    //every live record, loading ones included, sorted by id. a dead or unreadable record is never here
    public IReadOnlyList<RunningInfo> Running() =>
        ReadRecords().Select(r => r.State).OfType<ServeState>()
            .Where(s => Classify(s).State == PidState.Ours)
            .Select(Info)
            .ToList();

    //one model's server while it is live, loading included
    public RunningInfo? Running(string id) => LiveRecordOf(id) is { } s ? Info(s) : null;

    //the live server on a port, the one a session that talks to that port is talking to
    public RunningInfo? OnPort(int port) => Running().FirstOrDefault(r => r.Port == port);

    //the port a model answers on: its live server's, else the one its profile names
    public int AddressOf(Model model) => Running(model.Id)?.Port ?? model.Profile.Port;

    private static RunningInfo Info(ServeState s) => new(s.Model, s.Port, s.Started, s.Pid, s.Device);

    //every caller that decides asks here whether the model it wants is serving, and which others are. this class owns that fact, callers don't re-derive it
    internal ServingState Serving(string wantModelId)
    {
        var up = Running();
        if (up.FirstOrDefault(r => string.Equals(r.Model, wantModelId, StringComparison.Ordinal)) is { } mine)
            return new ServingState.ServingThis(mine);
        return up.Count == 0 ? new ServingState.Idle() : new ServingState.ServingOther(up);
    }

    private sealed record ServeState(int Pid, string Model, int Port, string Started,
        bool? Logged = null, int? ExitCode = null, string? ExitedAt = null, long? Created = null, string? Device = null);

    //the recorded server that stopped running, for the session that talks to its port. the code is null unless a foreground start saw it end
    internal sealed record DeadServer(string Model, int Pid, int? ExitCode, string? ExitedAt, int Port);

    //one model's record while its server is not live, with the port it held, so a session can tell whether it was its own
    internal DeadServer? Dead(string id) =>
        ReadRecord(id)?.State is { } s && Classify(s).State != PidState.Ours
            ? new DeadServer(s.Model, s.Pid, s.ExitCode, s.ExitedAt, s.Port)
            : null;

    //a record's file name and what it holds, a null state when it does not parse, so a status can name it and a stop can clear it
    private sealed record RecordFile(string Id, ServeState? State);

    //every record under servers, sorted by id so every table, question and restore has one order. start.lock, a .tmp and logs are never read
    private List<RecordFile> ReadRecords()
    {
        var found = new List<RecordFile>();
        string[] files;
        try { files = Directory.Exists(ServersDir) ? Directory.GetFiles(ServersDir, "*.json") : []; }
        catch (Exception) { return found; }
        foreach (var file in files)
        {
            if (!string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (ParseRecord(file, Path.GetFileNameWithoutExtension(file)) is { } read) found.Add(read);
        }
        found.Sort((x, y) =>
        {
            var folded = string.Compare(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);
            return folded != 0 ? folded : string.CompareOrdinal(x.Id, y.Id);
        });
        return found;
    }

    //one model's record, null when there is none or the id could not name a file under servers
    private RecordFile? ReadRecord(string id) => IsRecordId(id) ? ParseRecord(RecordPath(id), id) : null;

    private static bool IsRecordId(string id)
    {
        try { Gatto.Core.Models.ModelId.Validate(id); return true; }
        catch (GattoConfigException) { return false; }
    }

    //null when the file is gone, so a record deleted mid-read is no row. the file is read whole and closed at once, a writer's rename waits on it
    private static RecordFile? ParseRecord(string file, string id)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception) { return new RecordFile(id, null); }
        return new RecordFile(id, ParseState(bytes, id));
    }

    //only pid and port are required. a record that parses them must never hide a live server, and one with no model is named by its file
    private static ServeState? ParseState(byte[] bytes, string id)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;

            //pid and port must read, or this file can't describe a process and "not serving" is the honest answer
            if (!r.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out var pid)) return null;
            if (!r.TryGetProperty("port", out var portEl) || !portEl.TryGetInt32(out var port)) return null;

            return new ServeState(pid, OptionalString(r, "model") ?? id, port,
                OptionalString(r, "started") ?? "",
                r.TryGetProperty("log", out var logEl) && logEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? logEl.GetBoolean() : null,
                r.TryGetProperty("exited", out var codeEl) && codeEl.TryGetInt32(out var code) ? code : null,
                OptionalString(r, "exited_at"),
                r.TryGetProperty("created", out var createdEl) && createdEl.TryGetInt64(out var created) ? created : null,
                OptionalString(r, "device"));
        }
        catch (Exception)
        {
            return null;   //a corrupt or partial record reads as unreadable, it mustn't crash
        }
    }

    //what status shows when a record can't name the model, a word beats blanks and says what gatto knows
    internal const string UnknownModelId = "(unknown)";

    private static string? OptionalString(JsonElement root, string key) =>
        root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static byte[] Serialize(ServeState s)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("pid", s.Pid);
            w.WriteString("model", s.Model);
            w.WriteNumber("port", s.Port);
            w.WriteString("started", s.Started);
            if (s.Logged is bool logged) w.WriteBoolean("log", logged);
            if (s.ExitCode is int code) w.WriteNumber("exited", code);
            if (s.ExitedAt is { } at) w.WriteString("exited_at", at);
            if (s.Created is long created) w.WriteNumber("created", created);
            if (s.Device is { } device) w.WriteString("device", device);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    //a written record means a start was tried and this pid is the one to clean up. false when the rename was refused on every try
    private bool WriteRecord(string id, ServeState s)
    {
        //the temp file is named by the child's pid, so no id lengthens it and no read of the records takes it
        var tmp = Path.Combine(ServersDir, s.Pid.ToString(CultureInfo.InvariantCulture) + ".tmp");
        try
        {
            Directory.CreateDirectory(ServersDir);
            File.WriteAllBytes(tmp, Serialize(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return false;
        }
        var record = RecordPath(id);
        if (_retryRename(() => TryMove(tmp, record))) return true;
        TryDelete(tmp);
        return false;
    }

    private static bool TryMove(string from, string to)
    {
        try { File.Move(from, to, overwrite: true); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    //the first try and up to that many more, a pause before each, so a reader holding the record open has closed it
    internal static bool Retry(Func<bool> attempt, int tries, TimeSpan gap)
    {
        if (attempt()) return true;
        for (var i = 0; i < tries; i++)
        {
            Thread.Sleep(gap);
            if (attempt()) return true;
        }
        return false;
    }

    //a later write of a start's own record, under the start lock and only while the record still holds that start. a busy lock or a refusal leaves the server alone
    private void RewriteOwn(string id, ServeState mine, Func<ServeState, ServeState> change)
    {
        using var held = _takeLock(StartLock);
        if (held is null) return;
        if (ReadRecord(id)?.State is not { } now || now.Pid != mine.Pid || now.Created != mine.Created) return;
        WriteRecord(id, change(now));
    }

    //deletes a record only while it holds this pid and creation time, so a cleanup never takes a newer start's record
    private void CleanupRecord(string id, ServeState mine)
    {
        if (ReadRecord(id)?.State is { } now && now.Pid == mine.Pid && now.Created == mine.Created)
            TryDelete(RecordPath(id));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception) { } //best effort, a locked or missing file mustn't crash stop or status
    }

    private async Task<bool> HealthOkAsync(int port, CancellationToken ct)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(HealthReadDeadline);
        try
        {
            using var resp = await _http.GetAsync(
                $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/health", read.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   //let real cancellation bubble, the caller's poll loop catches it
        }
        catch (Exception)
        {
            return false;   //connection refused, not up yet, per-request timeout: all of them just mean not ready
        }
    }

    private static IReadOnlyList<string> TailLog(string log, int n)
    {
        try
        {
            if (!File.Exists(log)) return Array.Empty<string>();
            //the engine holds the file open for writing while it runs, and a plain read asks for a share it refuses, so the read allows a writer
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines.Count <= n ? lines : lines[^n..];
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    //real process seam (only the open-before-spawn ordering gets a unit test, the rest spawns for real)

    //the pump sets this on a thread-pool thread, both ends go through Volatile. nullable enums can't be volatile, so the fault is an int
    private const int NoLogFault = -1;
    private int _logPumpFault = NoLogFault;

    //drains the pump's one-shot fault, if it fired. called at every start-path exit, so a server that came up fine but could not write its log still says so.
    private void ReportLogPumpFault(string id, IServeListener listener)
    {
        var fault = System.Threading.Volatile.Read(ref _logPumpFault);
        if (fault != NoLogFault) listener.PumpFault(id, (ServeLogFault)fault);
    }

    //create the model's log first, then spawn. never open it after spawning (a failed open would leave an untracked server on the port)
    internal IServeProcess DefaultSpawn(ProcessStartInfo psi)
    {
        //foreground pipes aren't redirected, nothing to drain and no log, just spawn
        if (!psi.RedirectStandardOutput)
        {
            var fg = Process.Start(psi) ?? throw new InvalidOperationException("failed to start llama-server");
            fg.EnableRaisingEvents = true;
            return new RealServeProcess(fg);
        }

        //the server writes its log itself, since a detached server outlives the gatto that started it and a pump here would die with that gatto
        if (SpawnLog is { } log)
        {
            try
            {
                new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite).Dispose();
                psi.ArgumentList.Add("--log-file");
                psi.ArgumentList.Add(log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Threading.Volatile.Write(ref _logPumpFault, (int)ServeLogFault.NotOpened);   //losing the log must never cost the server
            }
        }

        SpawnHandles.InOwnSession(psi);

        //the engine outlives this gatto, so it must not hold the stdout a program reads this gatto through
        var proc = SpawnHandles.WithoutInheriting(SpawnHandles.StdOutputs(), () => Process.Start(psi))
            ?? throw new InvalidOperationException("failed to start llama-server");
        //drained while this gatto lives, a full unread pipe blocks the child, and the lines are already in the log
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.EnableRaisingEvents = true;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        return new RealServeProcess(proc);
    }

    private static IServeProcess? DefaultLookup(int pid)
    {
        try { return new RealServeProcess(Process.GetProcessById(pid)); }
        catch (ArgumentException) { return null; }   //thrown when no process has that pid
        catch (InvalidOperationException) { return null; }
    }

    private sealed class RealServeProcess(Process proc) : IServeProcess
    {
        public int Pid => proc.Id;
        //a dead or locked process throws when read, report HasExited and the guard keeps its hands off
        public bool HasExited { get { try { return proc.HasExited; } catch { return true; } } }
        public string ProcessName { get { try { return proc.ProcessName; } catch { return ""; } } }
        public void Kill() => proc.Kill(entireProcessTree: true);
        public int? ExitCode { get { try { return proc.HasExited ? proc.ExitCode : null; } catch { return null; } } }
        public long? Created => CreationTime(proc.Id);
    }

    //limited query access reads an elevated process too, and the file time is the number any other reader of the record computes
    internal static long? CreationTime(int pid)
    {
        if (OperatingSystem.IsLinux()) return LinuxCreationTime(pid);
        if (!OperatingSystem.IsWindows()) return null;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try { return GetProcessTimes(handle, out var created, out _, out _, out _) ? created : null; }
        finally { CloseHandle(handle); }
    }

    //field 22 of the stat line, in ticks since the boot. the name before it may hold spaces and brackets, so the count starts after the last one
    private static long? LinuxCreationTime(int pid)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine("/proc", pid.ToString(CultureInfo.InvariantCulture), "stat"));
            return long.TryParse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19], CultureInfo.InvariantCulture, out var ticks) ? ticks : null;
        }
        catch (Exception) { return null; }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

//what doctor's running-server line reads. the pid is there so a declined stop can name the process for Task Manager, the card when the log named one
public sealed record RunningInfo(string Model, int Port, string Started, int Pid = 0, string? Device = null);

//what is serving relative to what I want, always a full case. only read it through Match, a bool test drops the model name a deed trips on
public abstract record ServingState
{
    private ServingState() { }

    //the only way to read this, all three continuations required
    public abstract T Match<T>(
        Func<T> idle, Func<RunningInfo, T> servingThis, Func<IReadOnlyList<RunningInfo>, T> servingOther);

    //nothing of ours is serving (a stale or recycled record reads as this too)
    public sealed record Idle : ServingState
    {
        public override T Match<T>(
            Func<T> idle, Func<RunningInfo, T> servingThis, Func<IReadOnlyList<RunningInfo>, T> servingOther) => idle();
    }

    //our server holds the model the caller asked about, whatever else runs beside it
    public sealed record ServingThis(RunningInfo Running) : ServingState
    {
        public override T Match<T>(
            Func<T> idle, Func<RunningInfo, T> servingThis, Func<IReadOnlyList<RunningInfo>, T> servingOther) =>
            servingThis(Running);
    }

    //our servers are up with other models and none holds this one. the records travel so the caller can name what's actually loaded
    public sealed record ServingOther(IReadOnlyList<RunningInfo> Running) : ServingState
    {
        public override T Match<T>(
            Func<T> idle, Func<RunningInfo, T> servingThis, Func<IReadOnlyList<RunningInfo>, T> servingOther) =>
            servingOther(Running);
    }
}

//what AwaitReady found. don't collapse StillLoading into either neighbor: called ready it fakes an unreachable, called dead it blames a working server
public enum ServerReadiness
{
    //the /health probe answered
    Ready,
    //the budget ran out with the process alive. nothing is wrong, it just isn't ready yet
    StillLoading,
    //the recorded pid is gone, it exited during load
    Died,
}
