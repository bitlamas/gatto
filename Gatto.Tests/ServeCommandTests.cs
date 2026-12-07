using System.Diagnostics;
using System.Net;
using Gatto.Cli;
using Gatto.Roles.Serve;
using Gatto.Terminal;
using Gatto.Tests.Copy;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//gatto serve driven through the router, its manager built by the test with a scripted lookup, so no process is started or killed
[Collection("e2e")]
public class ServeCommandTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-serve-command-").FullName;
    private readonly TextWriter _origErr = Console.Error;
    private readonly StringWriter _stderr = new();
    private readonly StringWriter _stdout = new();
    private readonly Dictionary<int, FakeProc> _live = [];

    public ServeCommandTests()
    {
        Console.SetError(_stderr);
        WriteConfig(llamaServer: true);
    }

    public void Dispose()
    {
        Console.SetError(_origErr);
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }   //best effort, a leftover temp folder must not fail the run
    }

    private sealed class FakeProc(int pid) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public int KillCount { get; private set; }
        public void Kill() => KillCount++;
    }

    private sealed class Keys(params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public bool KeyAvailable => _q.Count > 0;
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
    }

    private static ConsoleKeyInfo Down => new('\0', ConsoleKey.DownArrow, false, false, false);
    private static ConsoleKeyInfo Enter => new('\r', ConsoleKey.Enter, false, false, false);

    //no listener answers, so a stop's check of the freed port reads it free
    private sealed class Refused : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("connection refused");
    }

    private void WriteConfig(bool llamaServer)
    {
        var exe = Path.Combine(_home, "llama-server.exe");
        File.WriteAllText(exe, "");
        var server = llamaServer ? $",\"llama_server\":{System.Text.Json.JsonSerializer.Serialize(exe)}" : "";
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            """{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local","glyphs":"unicode" """.TrimEnd() + server + "}");
    }

    private void PlantLive(string model, int pid, int port)
    {
        _live[pid] = new FakeProc(pid);
        PlantDead(model, pid, port);
    }

    private void PlantDead(string model, int pid, int port) =>
        ServeRecords.Plant(_home, model, $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"}""");

    private bool Recorded(string model) => File.Exists(ServeRecords.Record(_home, model));

    private int Run(bool interactive, Func<ProcessStartInfo, ServeManager.IServeProcess>? spawn, IKeySource? keys, params string[] argv)
    {
        using var scope = GattoApp.ManagerScope((home, binary) => new ServeManager(home, binary,
            spawn: spawn ?? (_ => throw new Xunit.Sdk.XunitException("spawn must not be called")),
            lookup: pid => _live.GetValueOrDefault(pid),
            http: new HttpClient(new Refused()) { Timeout = Timeout.InfiniteTimeSpan },
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30),
            portHeld: _ => false));
        var ctx = new CommandContext(_stdout, _home, interactive, null,
            Screen: new SyncSurface { Width = 80 }, Keys: keys ?? new Keys(), Stamp: CorpusFacts.Stamp);
        return GattoApp.RunAsync(argv, ctx).GetAwaiter().GetResult();
    }

    private int Run(params string[] argv) => Run(false, null, null, argv);

    //the header and the closing blank alone, as the command writes them, for a run that must write no row between
    private string HeaderOnly(string sub)
    {
        var w = new StringWriter();
        var glyphs = CommandBanner.GlyphsFor(_home);
        CommandBanner.WriteHeader(w, null, sub, glyphs, CorpusFacts.Stamp);
        new CliSurface(w, null, glyphs).Close();
        return w.ToString();
    }

    private string LastErrLine() => _stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Last(l => l.Trim().Length > 0);

    [Theory]
    [InlineData("stop")]
    [InlineData("stop", "--all")]
    public void A_stop_with_no_record_says_not_serving(params string[] words)
    {
        Assert.Equal(0, Run(["serve", .. words]));

        Assert.Contains("not serving\n", _stdout.ToString().Replace("\r\n", "\n"));
    }

    [Fact]
    public void A_bare_stop_with_one_live_and_one_dead_stops_the_one_and_clears_the_other()
    {
        PlantLive("a", 7001, 1235);
        PlantDead("b", 7002, 1236);

        Assert.Equal(0, Run("serve", "stop"));

        Assert.Equal(1, _live[7001].KillCount);
        Assert.False(Recorded("a"));
        Assert.False(Recorded("b"));
        Assert.Contains("b · stale record (pid 7002 gone), cleaned up", _stdout.ToString());
    }

    [Fact]
    public void Choosing_b_in_the_pick_stops_b_alone()
    {
        PlantLive("a", 7001, 1235);
        PlantLive("b", 7002, 1236);

        Assert.Equal(0, Run(true, null, new Keys(Down, Enter), "serve", "stop"));

        Assert.Equal(0, _live[7001].KillCount);
        Assert.Equal(1, _live[7002].KillCount);
        Assert.True(Recorded("a"));
        Assert.False(Recorded("b"));
    }

    [Fact]
    public void Esc_in_the_pick_stops_nothing()
    {
        PlantLive("a", 7001, 1235);
        PlantLive("b", 7002, 1236);

        Assert.Equal(0, Run(true, null, new Keys(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)), "serve", "stop"));

        Assert.All(_live.Values, p => Assert.Equal(0, p.KillCount));
        Assert.Contains("nothing stopped", _stdout.ToString());
    }

    [Fact]
    public void A_bare_stop_with_two_live_and_no_terminal_exits_2_and_stops_nothing()
    {
        PlantLive("a", 7001, 1235);
        PlantLive("b", 7002, 1236);

        Assert.Equal(2, Run("serve", "stop"));

        Assert.All(_live.Values, p => Assert.Equal(0, p.KillCount));
        Assert.True(Recorded("a") && Recorded("b"));
        Assert.Equal("gatto serve stop needs a model when several are served: a and b. gatto serve stop --all stops every one.", LastErrLine());
    }

    [Fact]
    public void Stop_a_over_its_dead_record_clears_it_with_the_stale_row()
    {
        PlantDead("a", 7001, 1235);

        Assert.Equal(0, Run("serve", "stop", "a"));

        Assert.False(Recorded("a"));
        Assert.Contains("a · stale record (pid 7001 gone), cleaned up", _stdout.ToString());
    }

    [Fact]
    public void Stop_a_over_no_record_says_not_serving_a()
    {
        PlantLive("b", 7002, 1236);

        Assert.Equal(0, Run("serve", "stop", "a"));

        Assert.Contains("not serving a", _stdout.ToString());
        Assert.Equal(0, _live[7002].KillCount);
    }

    [Fact]
    public void All_misused_is_a_usage_error_that_stops_nothing()
    {
        PlantLive("a", 7001, 1235);

        Assert.Equal(2, Run("serve", "stop", "a", "--all"));

        Assert.Equal(0, _live[7001].KillCount);
        Assert.StartsWith("--all goes with gatto serve stop, and takes no model.", _stderr.ToString());
    }

    private void WriteProfile(string id, string extra = "")
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, "models", id)).FullName;
        File.WriteAllText(Path.Combine(dir, "profile.json"),
            """{"files":[{"path":"m.gguf","active":true}],"port":1300,"context":8192""" + extra + "}");
    }

    //the warning is not the failure, so the config error follows it and is the last line a reader takes
    [Fact]
    public void A_start_that_sets_an_exposure_with_no_engine_exits_2_with_the_config_error_last()
    {
        WriteConfig(llamaServer: false);
        WriteProfile("a", ""","extra_args":["--host","0.0.0.0"]""");

        Assert.Equal(2, Run("serve", "start", "a", "--detach"));

        Assert.StartsWith("warning: this model binds --host 0.0.0.0", _stderr.ToString());
        Assert.Equal("set llama_server in gatto.json to your llama-server.exe path", LastErrLine());
        Assert.Equal(HeaderOnly("serve start"), _stdout.ToString());
    }

    //the spawn's exception reaches the backstop, which prints its message and nothing on stdout
    [Fact]
    public void A_start_whose_spawn_throws_exits_1_with_the_message_last_on_stderr()
    {
        WriteProfile("a");

        Assert.Equal(1, Run(false, _ => throw new InvalidOperationException("the engine would not start"), null, "serve", "start", "a", "--detach"));

        Assert.Equal("the engine would not start", LastErrLine());
        Assert.Equal(HeaderOnly("serve start"), _stdout.ToString());
    }

    private ServeManager Reader() => new(_home, "", spawn: null, lookup: pid => _live.GetValueOrDefault(pid),
        http: new HttpClient(new Refused()) { Timeout = Timeout.InfiniteTimeSpan },
        pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30));

    //a lost connection names the session's own dead server, and a dead record of its model on another port is not the session's
    [Fact]
    public void The_gone_line_names_the_sessions_dead_server_alone()
    {
        PlantDead("a", 7001, 41936);

        Assert.Null(ServeCommand.SessionDead(Reader(), "http://127.0.0.1:41935", "a"));

        PlantDead("a", 7001, 41935);
        var dead = ServeCommand.SessionDead(Reader(), "http://127.0.0.1:41935", "a");
        Assert.Contains("llama-server for a is not running", ServeLines.GoneLine(dead, GlyphSet.Unicode));
    }

    [Fact]
    public void Status_with_no_record_prints_the_not_serving_row()
    {
        Assert.Equal(0, Run("serve", "status"));

        Assert.Contains("not serving", _stdout.ToString());
        Assert.Contains("gatto serve start [model]", _stdout.ToString());
    }

    [Fact]
    public void Status_with_an_unreadable_record_prints_its_row_then_the_not_serving_row()
    {
        ServeRecords.Plant(_home, "a", "{ not json");

        Assert.Equal(0, Run("serve", "status"));

        var text = _stdout.ToString();
        Assert.True(text.IndexOf("unreadable record a.json", StringComparison.Ordinal) is >= 0 and var at
            && at < text.IndexOf("not serving", StringComparison.Ordinal));
        Assert.True(Recorded("a"));   //status reads and never deletes
    }
}
