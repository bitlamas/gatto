using System.Diagnostics;
using System.Net;
using Gatto.Cli;
using Gatto.Cli.Install;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Terminal;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Copy;

//the corpus is only as wide as the lines pinned here. the funnel cases reach two of ServeManager's twenty human lines, and the rest are driven here
public class ServeCorpusTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-servecorpus-").FullName;

    //the health answer is scripted rather than asked. a real request reaches whatever listens on that port, so a golden can record the opposite of its test's state
    private sealed class ScriptedHealth : HttpMessageHandler
    {
        public required Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) => Task.FromResult(Respond(request));
    }

    private static HttpClient Healthy() => new(new ScriptedHealth
    {
        Respond = _ => new HttpResponseMessage(HttpStatusCode.OK),
    });

    private static HttpClient Unreachable() => new(new ScriptedHealth
    {
        Respond = _ => throw new HttpRequestException("connection refused"),
    });

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { } //best effort, since a leftover temp folder must not fail the run
    }

    //the process the manager looks up, since a real one cannot be fixed to a pid a golden can hold
    private sealed class FakeProc : ServeManager.IServeProcess
    {
        public int Pid { get; init; } = CorpusFacts.Pid;
        public bool HasExited { get; set; }
        public string ProcessName { get; init; } = "llama-server";
        public Exception? KillThrows { get; init; }
        public int? ExitCode { get; init; }
        public void Kill() { if (KillThrows is not null) throw KillThrows; }
    }

    private string ServeJson => ServeRecords.Record(_home, CorpusFacts.ModelId);

    private string FakeLlama()
    {
        var p = Path.Combine(_home, "llama-server.exe");
        File.WriteAllText(p, "");
        return p;
    }

    //the started stamp is fixed, since serve status reports an age and a real one would move the golden every second
    private void WriteServeJson(int pid, string model, int port) =>
        ServeRecords.Plant(_home, model,
            $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"}""");

    private ServeManager Manager(Func<int, ServeManager.IServeProcess?> lookup,
        Func<ProcessStartInfo, ServeManager.IServeProcess>? spawn = null,
        HttpClient? http = null,
        Func<string, IReadOnlyList<string>?>? cardsOf = null,
        Func<Func<bool>, bool>? retryRename = null,
        Func<string, IDisposable?>? takeLock = null,
        Func<string, string, string, string?>? deviceFor = null) =>
        new(_home, FakeLlama(),
            spawn: spawn ?? (_ => throw new Xunit.Sdk.XunitException("spawn must not be called")),
            lookup: lookup,
            http: http ?? Unreachable(),
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromMilliseconds(120),
            cardsOf: cardsOf, retryRename: retryRename, takeLock: takeLock, deviceFor: deviceFor);

    //the first live server answers its health read and the second does not, so one table shows both live states
    private static HttpClient UpOnTheFirstPort() => new(new ScriptedHealth
    {
        Respond = r => new HttpResponseMessage(r.RequestUri!.Port == CorpusFacts.Port ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable),
    });

    private void PlantServer(string model, int pid, int port, string? device = null, string tail = "") =>
        ServeRecords.Plant(_home, model,
            $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"{{(device is null ? "" : $",\"device\":\"{device}\"")}}{{tail}}}""");

    //the status table at a width, written as the command writes it, the text returned for what a golden cannot say
    private string Table(string name, CorpusMode mode, int width, Func<int, ServeManager.IServeProcess?> lookup, HttpClient? http = null)
    {
        var (sink, listener) = Surfaced(mode);
        Manager(lookup, http: http ?? UpOnTheFirstPort()).StatusAsync(listener, width, CancellationToken.None).GetAwaiter().GetResult();
        var text = CorpusDriver.Visible(sink.ToString());
        CopyGolden.Check($"{name}-{mode}", text);
        return text;
    }

    private static Func<int, ServeManager.IServeProcess?> Live(params int[] pids) =>
        pid => pids.Contains(pid) ? new FakeProc { Pid = pid } : null;

    //the manager reports to the listener RunServeAsync hands it, so a test that renders elsewhere would pin a line no user sees
    private static (StringWriter Sink, IServeListener Listener) Surfaced(CorpusMode mode)
    {
        var sink = new StringWriter();
        var cli = new CliSurface(sink, CorpusDriver.ThemeFor(mode), CorpusDriver.Glyphs);
        return (sink, new ServeLines(cli, CorpusDriver.Glyphs));
    }

    private void Check(string name, CorpusMode mode, Action<IServeListener> drive)
    {
        var (sink, listener) = Surfaced(mode);
        drive(listener);
        CopyGolden.Check($"{name}-{mode}", CorpusDriver.Visible(sink.ToString()));
    }

    //the stop path

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STOP_A_LIVE_SERVER(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var proc = new FakeProc();
        Check("serve-stop-live", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null).Stop(CorpusFacts.ModelId, w));
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STOP_WHEN_THE_KILL_FAILS(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var proc = new FakeProc { KillThrows = new UnauthorizedAccessException("access is denied") };
        Check("serve-stop-kill-failed", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null).Stop(CorpusFacts.ModelId, w));
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STOP_WHEN_THE_PID_IS_SOMETHING_ELSE_NOW(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var other = new FakeProc { ProcessName = "notepad" };
        Check("serve-stop-not-ours", mode, w =>
            Manager(pid => pid == other.Pid ? other : null).Stop(CorpusFacts.ModelId, w));
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STOP_WHEN_THE_PID_IS_GONE(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        Check("serve-stop-stale", mode, w =>
            Manager(_ => null).Stop(CorpusFacts.ModelId, w));
    }

    //the status path

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_WHEN_THE_RECORD_IS_STALE(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        Check("serve-status-stale", mode, w =>
            Manager(_ => null).StatusAsync(w, 200, CancellationToken.None)
                .GetAwaiter().GetResult());
    }

    //a foreground start saw its server end, so status names the code. the record holds no time, since a golden cannot hold a time zone
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_WHEN_A_FOREGROUND_SERVER_DIED(CorpusMode mode)
    {
        ServeRecords.Plant(_home, CorpusFacts.ModelId,
            $$"""{"pid":{{CorpusFacts.Pid}},"model":"{{CorpusFacts.ModelId}}","port":{{CorpusFacts.Port}},"started":"2026-09-15T12:00:00Z","log":false,"exited":-1073741819}""");
        Check("serve-status-died-foreground", mode, w =>
            Manager(_ => null).StatusAsync(w, 200, CancellationToken.None)
                .GetAwaiter().GetResult());
    }

    //a detached server died with nothing watching, so the code is unknown and its own log's last lines are shown
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_WHEN_A_DETACHED_SERVER_DIED(CorpusMode mode)
    {
        ServeRecords.Plant(_home, CorpusFacts.ModelId,
            $$"""{"pid":{{CorpusFacts.Pid}},"model":"{{CorpusFacts.ModelId}}","port":{{CorpusFacts.Port}},"started":"2026-09-15T12:00:00Z","log":true}""");
        ServeRecords.PlantLog(_home, CorpusFacts.ModelId, "srv  update_slots: all slots are idle\nggml_vulkan: Device lost\n");
        Check("serve-status-died-detached", mode, w =>
            Manager(_ => null).StatusAsync(w, 200, CancellationToken.None)
                .GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_WHEN_THE_SERVER_DOES_NOT_ANSWER(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var proc = new FakeProc();
        Check("serve-status-unhealthy", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, http: Unreachable())
                .StatusAsync(w, 200, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_WHEN_THE_SERVER_ANSWERS(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var proc = new FakeProc();
        Check("serve-status-healthy", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, http: Healthy())
                .StatusAsync(w, 200, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the start path

    private static Model ModelFor(string llamaServer, string? device = null, params string[] extraArgs) => new(
        CorpusFacts.ModelId,
        new ModelProfile([new ModelFile("m.gguf", null, true)], CorpusFacts.Port, 8192,
            null, null, null, null, null, extraArgs, null, llamaServer, Device: device),
        null, null);

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_WHEN_ONE_IS_ALREADY_SERVING(CorpusMode mode)
    {
        WriteServeJson(CorpusFacts.Pid, CorpusFacts.ModelId, CorpusFacts.Port);
        var proc = new FakeProc();
        var bin = FakeLlama();
        Check("serve-start-already", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null)
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_DETACHED_THAT_NEVER_BECOMES_READY(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        Check("serve-start-still-loading", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_DETACHED_THAT_BECOMES_READY(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        Check("serve-start-ready", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Healthy())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_WHEN_THE_SERVER_EXITS_BEFORE_IT_IS_READY(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777, HasExited = true };
        var bin = FakeLlama();
        Check("serve-start-died", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the model's log exists, so the failure prints its last lines rather than the no-log note
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_THAT_DIES_WITH_A_LOG_TAIL(CorpusMode mode)
    {
        ServeRecords.PlantLog(_home, CorpusFacts.ModelId,
            string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line {i} of the engine's log")));
        var proc = new FakeProc { Pid = 7777, HasExited = true };
        var bin = FakeLlama();
        Check("serve-start-died-tail", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the engine's log names the other card, so the start stops the server and says both names
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_THAT_LANDS_ON_THE_WRONG_CARD(CorpusMode mode)
    {
        ServeRecords.PlantLog(_home, CorpusFacts.ModelId,
            "0.00.297.169 I llama_prepare_model_devices: using device Vulkan1 (Invented Card B) (unknown id) - 7000 MiB free\n");
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        Check("serve-start-wrong-device", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Healthy())
                .StartAsync(ModelFor(bin, "Invented Card A"), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the profile names a card and the log never said which was taken, so the start says so once and goes on
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_WHOSE_LOG_NAMES_NO_CARD(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        Check("serve-start-device-unread", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Healthy())
                .StartAsync(ModelFor(bin, "Invented Card A"), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the foreground start, whose three lines only this path prints, since ctrl+c arrives while gatto holds the terminal
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_IN_THE_FOREGROUND_UNTIL_CTRL_C(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        using var cts = new CancellationTokenSource();
        cts.Cancel();   //stands in for ctrl+c arriving while the child holds the terminal
        Check("serve-start-cancelled", mode, listener =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), listener, cts.Token, foreground: true)
                .GetAwaiter().GetResult());
    }

    //the child goes down on its own while gatto is attached, a different event from a stop the user asked for
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void FOREGROUND_WHEN_THE_SERVER_GOES_DOWN_ON_ITS_OWN(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777, HasExited = true };
        var bin = FakeLlama();
        Check("serve-start-foreground-exited", mode, listener =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), listener, CancellationToken.None, foreground: true)
                .GetAwaiter().GetResult());
    }

    //the same event when the process gave a code, a crash code here so the hex form is pinned
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void FOREGROUND_WHEN_THE_SERVER_GOES_DOWN_WITH_A_CODE(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777, HasExited = true, ExitCode = -1073741819 };
        var bin = FakeLlama();
        Check("serve-start-foreground-exited-code", mode, listener =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), listener, CancellationToken.None, foreground: true)
                .GetAwaiter().GetResult());
    }

    //driven on the listener, since the manager reaches these rows only through a real engine's listing
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_WHOSE_CARD_THE_ENGINE_DOES_NOT_LIST(CorpusMode mode) =>
        Check("serve-start-card-not-listed", mode, w => w.CardNotListed(CorpusFacts.ModelId, "Invented Card A", ["Invented Card B", "Invented Card C"], $@"C:\home\.gatto\models\{CorpusFacts.ModelId}\profile.json"));

    //the row is driven on the listener, since the manager reaches it only with a real listener on the port
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STOP_THAT_LEAVES_THE_PORT_HELD(CorpusMode mode) =>
        Check("serve-stop-port-held", mode, w => w.StoppedPortHeld(CorpusFacts.ModelId, CorpusFacts.Pid, CorpusFacts.Port));

    //the detached start through a pipe, where each rung commits once. no golden covers the painted face, since its frames depend on how long the poll takes
    [Theory]
    [InlineData(CorpusMode.Plain)]
    public async Task START_DETACHED_WITH_THE_WAIT_ON_SCREEN(CorpusMode mode)
    {
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        var sink = new StringWriter();
        var cli = new CliSurface(sink, CorpusDriver.ThemeFor(mode), CorpusDriver.Glyphs);
        using var tick = new TickLine(sink, CorpusDriver.ThemeFor(mode) is not null,
            windowWidth: () => 100);
        var row = LoadingLine.Over(tick, CorpusDriver.Glyphs, CorpusDriver.ThemeFor(mode));
        var lines = new ServeLines(cli, CorpusDriver.Glyphs, new StartWatch(
            elapsed => row.Draw(elapsed, CorpusFacts.ModelId, "~23.8 GB"), tick.Finish, "~23.8 GB"));

        await Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
            .StartAsync(ModelFor(bin), lines, CancellationToken.None);
        tick.Finish();
        cli.Close();

        CopyGolden.Check($"serve-start-detached-watched-{mode}", CorpusDriver.Visible(sink.ToString()));
    }

    //two live servers, the first up with a card and a long id, the second still loading, laid out to the width given
    private string TwoServers(string name, CorpusMode mode, int width)
    {
        PlantServer(CorpusFacts.LongModelId, CorpusFacts.Pid, CorpusFacts.Port, "Invented Card A");
        PlantServer(CorpusFacts.ModelId, CorpusFacts.Pid + 1, CorpusFacts.Port + 1);
        return Table(name, mode, width, Live(CorpusFacts.Pid, CorpusFacts.Pid + 1));
    }

    //each case plants its records and prints the table at a terminal's 80 columns
    private string OneTable(string name, CorpusMode mode, string which)
    {
        switch (which)
        {
            case "underscores":
                PlantServer("qwen-_q4_", CorpusFacts.Pid, CorpusFacts.Port, "Invented *Card* B");
                return Table(name, mode, 80, Live(CorpusFacts.Pid));
            case "one-dead":
                PlantServer(CorpusFacts.ModelId, CorpusFacts.Pid, CorpusFacts.Port);
                PlantServer(CorpusFacts.LongModelId, CorpusFacts.Pid + 1, CorpusFacts.Port + 1, tail: ",\"log\":true");
                ServeRecords.PlantLog(_home, CorpusFacts.LongModelId, "srv  update_slots: all slots are idle\nggml_vulkan: Device lost\n");
                return Table(name, mode, 80, Live(CorpusFacts.Pid));
            case "two-dead":
                PlantServer(CorpusFacts.ModelId, CorpusFacts.Pid, CorpusFacts.Port, tail: ",\"log\":false,\"exited\":-1073741819");
                PlantServer(CorpusFacts.LongModelId, CorpusFacts.Pid + 1, CorpusFacts.Port + 1, tail: ",\"log\":true");
                ServeRecords.PlantLog(_home, CorpusFacts.LongModelId, "");
                return Table(name, mode, 80, Live());
            default:
                ServeRecords.Plant(_home, CorpusFacts.ModelId, "{ not json");
                return Table(name, mode, 80, Live());
        }
    }

    //another model holds the profile's port, so the start takes the next one and says so before it is ready
    private void StartOnAMovedPort(CorpusMode mode)
    {
        PlantServer(CorpusFacts.LongModelId, CorpusFacts.Pid, CorpusFacts.Port);
        var proc = new FakeProc { Pid = 7777 };
        var bin = FakeLlama();
        Check("serve-start-moved-port", mode, w =>
            Manager(pid => pid == proc.Pid || pid == CorpusFacts.Pid ? new FakeProc { Pid = pid } : null, spawn: _ => proc, http: Healthy())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    private sealed class Keys(params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public bool KeyAvailable => _q.Count > 0;
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
    }

    //the question a bare stop asks among several servers, its rows in the records' order as the command builds them, left with Esc
    private void ThePick(CorpusMode mode)
    {
        var screen = new SyncSurface { Width = 80 };
        var ask = UninstallConsent.Prompter(CorpusDriver.ThemeFor(mode), screen,
            new Keys(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)), CorpusDriver.Glyphs, ServeLines.PickFooter);
        RunningInfo[] up = [new(CorpusFacts.ModelId, CorpusFacts.Port, "2026-09-15T12:00:00Z"), new(CorpusFacts.LongModelId, CorpusFacts.Port + 1, "2026-09-15T12:00:00Z")];

        Assert.Null(ask(ServeLines.PickQuestion, [.. up.Select(r => ServeLines.PickRow(r, CorpusDriver.Glyphs)), ServeLines.PickAll]));
        CopyGolden.Check($"serve-stop-pick-{mode}", CorpusDriver.Visible(screen.Text));
    }

    //each start that returns 1, set up from nothing
    private int FailingStart(string which, IServeListener w)
    {
        var bin = FakeLlama();
        var ct = CancellationToken.None;
        switch (which)
        {
            case "port-held":
                PlantServer(CorpusFacts.LongModelId, CorpusFacts.Pid, CorpusFacts.Port);
                return Manager(Live(CorpusFacts.Pid)).StartAsync(ModelFor(bin), w, ct, onPort: CorpusFacts.Port).GetAwaiter().GetResult();
            case "busy":
                return Manager(Live(), takeLock: _ => null).StartAsync(ModelFor(bin), w, ct).GetAwaiter().GetResult();
            case "already":
                PlantServer(CorpusFacts.ModelId, CorpusFacts.Pid, CorpusFacts.Port);
                return Manager(Live(CorpusFacts.Pid)).StartAsync(ModelFor(bin), w, ct).GetAwaiter().GetResult();
            case "died":
                var dead = new FakeProc { Pid = 7777, HasExited = true };
                return Manager(pid => pid == dead.Pid ? dead : null, spawn: _ => dead).StartAsync(ModelFor(bin), w, ct).GetAwaiter().GetResult();
            case "card-not-listed":
                return Manager(Live(), cardsOf: _ => ["Invented Card B"], deviceFor: (_, _, _) => null)
                    .StartAsync(ModelFor(bin, "Invented Card A", "-dev", "Vulkan0"), w, ct).GetAwaiter().GetResult();
            default:
                var child = new FakeProc { Pid = 7777 };
                return Manager(pid => pid == child.Pid ? child : null, spawn: _ => child, retryRename: _ => false)
                    .StartAsync(ModelFor(bin), w, ct).GetAwaiter().GetResult();
        }
    }

    private void FailingGolden(string which, CorpusMode mode) =>
        Check($"serve-start-{which}", mode, w => Assert.Equal(1, FailingStart(which, w)));

    private string FirstRowOfAFailingStart(string which)
    {
        var (sink, listener) = Surfaced(CorpusMode.Plain);
        Assert.Equal(1, FailingStart(which, listener));
        return sink.ToString().Split('\n').First(l => l.Trim().Length > 0);
    }

    //the model's log exists and is empty, so the failure reads differently from both the tail and the no-log arms
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_THAT_DIES_WITH_AN_EMPTY_LOG(CorpusMode mode)
    {
        ServeRecords.PlantLog(_home, CorpusFacts.ModelId, "");
        var proc = new FakeProc { Pid = 7777, HasExited = true };
        var bin = FakeLlama();
        Check("serve-start-died-empty-log", mode, w =>
            Manager(pid => pid == proc.Pid ? proc : null, spawn: _ => proc, http: Unreachable())
                .StartAsync(ModelFor(bin), w, CancellationToken.None).GetAwaiter().GetResult());
    }

    //the status table at a terminal's 60 columns, where the long id wraps inside its column
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_TWO_SERVERS_AT_A_TERMINAL(CorpusMode mode) => TwoServers("serve-status-two-at-a-terminal", mode, 60);

    //200 columns hold every cell, so each server is one line and the long id is whole
    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_TWO_SERVERS_NOT_INTERACTIVE(CorpusMode mode)
    {
        var lines = TwoServers("serve-status-two-not-interactive", mode, 200).Split('\n');

        Assert.Single(lines, l => l.Contains(CorpusFacts.LongModelId));
        Assert.Single(lines, l => l.Contains(CorpusFacts.ModelId));
    }

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_AN_ID_WITH_UNDERSCORES(CorpusMode mode) =>
        Assert.Contains("qwen-_q4_", OneTable("serve-status-underscores", mode, "underscores"));

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_A_LIVE_AND_A_DEAD_SERVER(CorpusMode mode) => OneTable("serve-status-one-dead", mode, "one-dead");

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_TWO_DEAD_SERVERS(CorpusMode mode) => OneTable("serve-status-two-dead", mode, "two-dead");

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void STATUS_OF_AN_UNREADABLE_RECORD(CorpusMode mode) => OneTable("serve-status-unreadable", mode, "unreadable");

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void START_ON_A_MOVED_PORT(CorpusMode mode) => StartOnAMovedPort(mode);

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void THE_PICK_OF_A_BARE_STOP(CorpusMode mode) => ThePick(mode);

    [Theory]
    [InlineData("port-held", CorpusMode.Dark)]
    [InlineData("port-held", CorpusMode.Plain)]
    [InlineData("busy", CorpusMode.Dark)]
    [InlineData("busy", CorpusMode.Plain)]
    [InlineData("record-not-written", CorpusMode.Dark)]
    [InlineData("record-not-written", CorpusMode.Plain)]
    public void A_START_THAT_FAILS(string which, CorpusMode mode) => FailingGolden(which, mode);

    //a reader of a failed start takes the first row, so that row is the failure's own fact
    [Theory]
    [InlineData("port-held", "port 1235 is held")]
    [InlineData("busy", "another gatto is starting a server")]
    [InlineData("already", "already serving")]
    [InlineData("died", "llama-server exited before it became ready")]
    [InlineData("card-not-listed", "the engine lists no card named")]
    [InlineData("record-not-written", "record could not be written")]
    public void A_FAILING_STARTS_FIRST_ROW_IS_ITS_FAILURE(string which, string fact) =>
        Assert.Contains(fact, FirstRowOfAFailingStart(which));
}
