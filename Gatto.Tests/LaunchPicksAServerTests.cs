using System.Text.Json;
using Gatto.Cli;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//a launch on the local endpoint among servers of ours, and the session it opens. a model is never answered by another model's server, and a bare launch takes the one server up
[Collection("e2e")]
public sealed class LaunchPicksAServerTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-pick-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-pick-cwd-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;
    private readonly TextReader _origIn = Console.In;
    private readonly FakeOpenAiServer _low = new();
    private readonly FakeOpenAiServer _high = new();
    private readonly IDisposable _probeRoom = GattoApp.ProbeDeadlineScope(TimeSpan.FromSeconds(30));   //the assertions read the probe's answer, so the suite's load must not turn them into a race

    public LaunchPicksAServerTests()
    {
        //two fake servers whose ports are taken in order, so the start that moves off the lower one lands on the higher one
        if (Port(_high) < Port(_low)) (_low, _high) = (_high, _low);
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
        File.WriteAllText(Path.Combine(_home, "llama-server.exe"), "");
    }

    public void Dispose()
    {
        _probeRoom.Dispose();
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Console.SetIn(_origIn);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        _low.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _high.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try { Directory.Delete(_home, true); } catch (Exception) { }
        try { Directory.Delete(_cwd, true); } catch (Exception) { }
    }

    private static int Port(FakeOpenAiServer s) => new Uri(s.BaseUrl).Port;
    private int Low => Port(_low);
    private int High => Port(_high);

    private sealed class Proc(int pid) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public int Kills { get; private set; }
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public void Kill() => Kills++;
    }

    private sealed class HealthUp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    private readonly Dictionary<int, Proc> _live = [];
    //the port each spawn was handed, in order
    private readonly List<int> _spawned = [];
    private int _nextPid = 7100;
    private bool _lockHeld;
    private bool _holdBelowHigh = true;
    //runs as the session reads its first line, after the launch is done
    private Action? _midSession;

    private FakeOpenAiServer? FakeOn(int port) => port == Low ? _low : port == High ? _high : null;

    //every manager the launch builds comes from here, with the planted pids alive, health up and each spawn a live process. the ports below the higher server are held
    private IDisposable Servers() => GattoApp.ManagerScope((home, binary) => new ServeManager(home, binary,
        spawn: psi =>
        {
            var port = int.Parse(psi.ArgumentList[psi.ArgumentList.IndexOf("--port") + 1], System.Globalization.CultureInfo.InvariantCulture);
            _spawned.Add(port);
            //the fake on that port answers with the weights the spawn was handed
            var weights = Path.GetFileName(psi.ArgumentList[psi.ArgumentList.IndexOf("-m") + 1]);
            if (FakeOn(port) is { } fake) fake.PropsResponse = new FakeResponse(Body: JsonSerializer.Serialize(new { model_path = weights }));
            var p = new Proc(_nextPid++);
            lock (_live) _live[p.Pid] = p;
            return p;
        },
        lookup: pid => { lock (_live) return _live.GetValueOrDefault(pid); },
        http: new HttpClient(new HealthUp()) { Timeout = Timeout.InfiniteTimeSpan },
        pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30),
        listeners: () => _holdBelowHigh ? Enumerable.Range(Low, High - Low).ToHashSet() : [],
        takeLock: _lockHeld ? _ => null : null));

    private Proc Up(string model, int port, int pid)
    {
        var p = new Proc(pid);
        lock (_live) _live[pid] = p;
        ServeRecords.Plant(_home, model, $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"}""");
        return p;
    }

    //the process is gone and its record stays, as after a stop from outside gatto
    private void Gone(int pid) { lock (_live) _live.Remove(pid); }

    private void Config(string defaultModel, string? defaultRole = null, string? baseUrl = null)
    {
        var binary = JsonSerializer.Serialize(Path.Combine(_home, "llama-server.exe"));
        var role = defaultRole is null ? "" : $",\"default_role\":\"{defaultRole}\"";
        var local = baseUrl is null ? "{}" : "{\"base_url\":\"" + baseUrl + "\"}";
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            "{\"endpoints\":{\"local\":" + local + "},\"defaults\":{\"local\":{\"model\":\"" + defaultModel + "\"}},\"default_endpoint\":\"local\",\"llama_server\":" + binary + role + "}");
    }

    private void Role(string name, string model)
    {
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", name + ".json"), "{\"model\":\"" + model + "\"}");
    }

    private void Model(string id, int port, bool autoServe = true)
    {
        var dir = Path.Combine(_home, "models", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"),
            $$"""{"files":[{"path":"{{id}}.gguf","active":true}],"port":{{port}},"context":8192,"auto_serve":{{(autoServe ? "true" : "false")}}}""");
    }

    private static FakeResponse Props(string id) => new(Body: $$"""{"model_path":"{{id}}.gguf"}""");

    private static FakeResponse Completion(string text) => new(Frames:
    [
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{text}\"}},\"finish_reason\":null}}]}}\n\n",
        "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n",
        "data: [DONE]\n\n",
    ]);

    private static string ModelOf(FakeOpenAiServer server) => server.LastRequestBody!.Value.GetProperty("model").GetString()!;

    private static string ToolCall(string name, string argsJson) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new object[] { new
        {
            index = 0,
            delta = new { tool_calls = new object[] { new { index = 0, id = "t1", function = new { name, arguments = argsJson } } } },
            finish_reason = (string?)null,
        } },
    }) + "\n\n";

    private sealed class Lines(string text, Action? first) : StringReader(text)
    {
        private Action? _first = first;
        public override string? ReadLine()
        {
            Interlocked.Exchange(ref _first, null)?.Invoke();
            return base.ReadLine();
        }
    }

    private async Task<(int Exit, string Out)> Run(string input, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetIn(new Lines(input, _midSession));
        Console.SetOut(stdout);
        Console.SetError(stderr);
        var exit = await GattoApp.RunAsync(args);
        return (exit, stdout + "\n" + stderr);
    }

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    //a holds b's profile port, so b's start moves to the next free one, the session talks to it there, and the moved port is said once
    private void BesideA()
    {
        Config("model-a");
        Model("model-a", Low);
        Model("model-b", Low);
        Up("model-a", Low, 7001);
        _low.PropsResponse = Props("model-a");
        _high.PropsResponse = Props("model-b");
        _high.Enqueue(Completion("from b"));
    }

    [Fact]
    public async Task DASH_M_B_BESIDE_A_ON_ITS_PORT_STARTS_B_ON_THE_NEXT_PORT_AND_TALKS_TO_IT_THERE()
    {
        BesideA();
        using var servers = Servers();

        var (exit, said) = await Run("hello\n/quit\n", "-m", "model-b");

        Assert.Equal(0, exit);
        Assert.Equal([High], _spawned);
        Assert.Equal("model-b", ModelOf(_high));
        Assert.Equal(0, _low.RequestCount);
        Assert.Equal(1, Count(said, $"port {Low} in use"));
        Assert.Contains($"model-b on {High}", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_ROLE_FILE_THAT_NAMES_B_DOES_THE_SAME()
    {
        BesideA();
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", "seat.json"), """{"model":"model-b"}""");
        Config("model-a", defaultRole: "seat");
        using var servers = Servers();

        var (exit, said) = await Run("hello\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal([High], _spawned);
        Assert.Equal("model-b", ModelOf(_high));
        Assert.Equal(1, Count(said, $"port {Low} in use"));
    }

    [Fact]
    public async Task DASH_P_DASH_M_B_BESIDE_A_EXITS_1_NAMING_BOTH_AND_SPAWNS_NOTHING()
    {
        BesideA();
        using var servers = Servers();

        var (exit, said) = await Run("", "-m", "model-b", "-p", "hi");

        Assert.Equal(1, exit);
        Assert.Contains(ServeNotice.NotServedHolds("model-b", Low, "model-a"), said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
        Assert.Equal(0, _low.RequestCount);
    }

    [Fact]
    public async Task WITH_AUTO_SERVE_OFF_DASH_M_B_BESIDE_A_EXITS_1_NAMING_BOTH()
    {
        BesideA();
        Model("model-b", Low, autoServe: false);
        using var servers = Servers();

        var (exit, said) = await Run("/quit\n", "-m", "model-b");

        Assert.Equal(1, exit);
        Assert.Contains(ServeNotice.NotServedHolds("model-b", Low, "model-a"), said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
    }

    [Fact]
    public async Task A_STILL_LOADING_AND_ANSWERING_NOTHING_IS_NAMED_BY_ITS_RECORD()
    {
        BesideA();
        _low.PropsResponse = null;
        using var servers = Servers();

        var (exit, said) = await Run("", "-m", "model-b", "-p", "hi");

        Assert.Equal(1, exit);
        Assert.Contains(ServeNotice.NotServedHolds("model-b", Low, "model-a"), said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
    }

    [Fact]
    public async Task DASH_M_B_DOES_NOT_WAIT_FOR_A_LOADING_ON_ITS_PORT()
    {
        BesideA();
        _low.PropsResponse = null;
        using var servers = Servers();

        var (exit, said) = await Run("/quit\n", "-m", "model-b");

        Assert.Equal(0, exit);
        Assert.Equal([High], _spawned);
        Assert.DoesNotContain("model-a…", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_START_THAT_FINDS_B_ALREADY_LIVE_ATTACHES_AT_ITS_RECORD_AND_SAYS_NO_REFUSAL()
    {
        BesideA();
        //another launch starts b between this launch's pick and its start, at the probe of a
        _low.OnNextRequest = () => Up("model-b", High, 7002);
        using var servers = Servers();

        var (exit, said) = await Run("hello\n/quit\n", "-m", "model-b");

        Assert.Equal(0, exit);
        Assert.Empty(_spawned);
        Assert.Equal("model-b", ModelOf(_high));
        Assert.DoesNotContain("already serving", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_START_ANOTHER_GATTO_HOLDS_EXITS_1_WITH_THE_BUSY_ROW_ALONE()
    {
        BesideA();
        _lockHeld = true;
        using var servers = Servers();

        var (exit, said) = await Run("/quit\n", "-m", "model-b");

        Assert.Equal(1, exit);
        Assert.Contains("another gatto is starting a server", said, StringComparison.Ordinal);
        Assert.DoesNotContain("is not being served", said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
    }

    [Fact]
    public async Task A_BARE_LAUNCH_WITH_THE_DEFAULT_DOWN_AND_TWO_OTHERS_UP_STARTS_THE_DEFAULT()
    {
        Config("model-c");
        Model("model-a", Low);
        Model("model-b", Low);
        Model("model-c", Low);
        Up("model-a", Low, 7001);
        Up("model-b", High, 7002);
        _low.PropsResponse = Props("model-a");
        using var servers = Servers();

        var (exit, _) = await Run("/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal([High + 1], _spawned);
        Assert.Equal(0, _low.RequestCount);
    }

    //b's profile names the lower port and its server moved to the higher one
    private void OneOtherUpMoved(bool brokenProfile)
    {
        Config("model-c");
        Model("model-c", 41939, autoServe: false);
        Model("model-b", Low);
        if (brokenProfile) File.WriteAllText(Path.Combine(_home, "models", "model-b", "profile.json"), "{ not json");
        Up("model-b", High, 7002);
        _high.PropsResponse = Props("model-b");
        _high.Enqueue(Completion("from b"));
    }

    [Fact]
    public async Task A_BARE_LAUNCH_BESIDE_ONE_OTHER_ON_A_MOVED_PORT_ARMS_IT_THERE_AND_SAYS_SO()
    {
        OneOtherUpMoved(brokenProfile: false);
        using var servers = Servers();

        var (exit, said) = await Run("hello\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Empty(_spawned);
        Assert.Equal("model-b", ModelOf(_high));
        Assert.Contains($"using model-b, served on :{High}", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_BROKEN_PROFILE_OF_THE_ONE_OTHER_LEAVES_THE_LAUNCH_ON_THE_DEFAULT_AT_ITS_ADDRESS()
    {
        OneOtherUpMoved(brokenProfile: true);
        using var servers = Servers();

        var (exit, said) = await Run("/quit\n");

        Assert.Equal(0, exit);
        Assert.Empty(_spawned);
        Assert.Equal(0, _high.RequestCount);
        Assert.Contains("nothing is serving model-c", said, StringComparison.Ordinal);
    }

    private string Session => $"http://127.0.0.1:{High}";

    //the session's server is b on the moved port, and every profile names the lower one
    private Proc InSessionOnBMoved(string? baseUrl = null)
    {
        Config("model-b", baseUrl: baseUrl);
        Model("model-a", Low);
        Model("model-b", Low);
        Model("model-c", Low);
        Role("onb", "model-b");
        _high.PropsResponse = Props("model-b");
        return Up("model-b", High, 7002);
    }

    private static string Refusals(string said) =>
        string.Join(" | ", said.Split('\n').Where(l => l.Contains("Restart gatto", StringComparison.Ordinal)
            || l.Contains("wants endpoint", StringComparison.Ordinal) || l.Contains("Open it with", StringComparison.Ordinal)));

    [Fact]
    public async Task ROLE_TO_A_ROLE_ON_B_IS_NOT_REFUSED_IN_A_SESSION_ON_A_MOVED_PORT()
    {
        InSessionOnBMoved();
        using var servers = Servers();

        var (exit, said) = await Run("/role onb\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Contains("onb", said, StringComparison.Ordinal);
    }

    //run_agent calls RefuseRole on every call, so a refusal there would fail each subagent of a session on a moved port
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RUN_AGENT_OF_THE_DEFAULT_ROLE_IS_NOT_REFUSED_IN_A_SESSION_ON_A_MOVED_PORT(bool baseUrlSet)
    {
        InSessionOnBMoved(baseUrlSet ? $"http://127.0.0.1:{Low}" : null);
        _high.Enqueue(new FakeResponse(Frames: [ToolCall("run_agent", """{"role":"default","task":"look it up"}"""),
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n", "data: [DONE]\n\n"]));
        _high.Enqueue(Completion("child done"));
        _high.Enqueue(Completion("done"));
        using var servers = Servers();

        var (exit, _) = await Run("go\n/quit\n", "--yes");

        Assert.Equal(0, exit);
        var tool = _high.RequestBodies[^1].GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.Contains("child done", tool.GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MODEL_B_ARMS_WITH_NO_SWAP_IN_A_SESSION_ON_A_MOVED_PORT()
    {
        var b = InSessionOnBMoved();
        using var servers = Servers();

        var (exit, said) = await Run("/model model-b\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Empty(_spawned);
        Assert.Equal(0, b.Kills);
    }

    //c's profile names the port b's profile names, which the session's model was to serve on, and d's names the session's own port
    [Theory]
    [InlineData("model-c")]
    [InlineData("model-d")]
    public async Task A_MODEL_THAT_IS_DOWN_SWAPS_ON_THE_SESSIONS_MOVED_PORT(string model)
    {
        var b = InSessionOnBMoved();
        Model("model-d", High);
        using var servers = Servers();

        var (exit, said) = await Run($"/model {model}\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Equal([High], _spawned);
        Assert.Equal(1, b.Kills);
    }

    [Fact]
    public async Task A_MODEL_THAT_IS_DOWN_ON_ANOTHER_PORT_IS_REFUSED_BY_ITS_PROFILE()
    {
        var b = InSessionOnBMoved();
        Model("model-e", 41939);
        using var servers = Servers();

        var (exit, said) = await Run("/model model-e\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Contains($"model-e's profile names port 41939, and this session is on {Session}. Open it with gatto -m model-e in a new session.",
            said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
        Assert.Equal(0, b.Kills);
    }

    [Fact]
    public async Task A_MODEL_UP_ELSEWHERE_IS_REFUSED_AND_NOTHING_IS_STOPPED()
    {
        var b = InSessionOnBMoved();
        var a = Up("model-a", Low, 7001);
        using var servers = Servers();

        var (exit, said) = await Run("/model model-a\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Contains(ServeNotice.ServedElsewhereFromSession("model-a", Low, Session), said, StringComparison.Ordinal);
        Assert.Empty(_spawned);
        Assert.Equal(0, a.Kills);
        Assert.Equal(0, b.Kills);
    }

    [Theory]
    [InlineData("model-b")]
    [InlineData("model-c")]
    public async Task AFTER_B_IS_STOPPED_FROM_OUTSIDE_A_MODEL_STARTS_ON_THE_SESSIONS_PORT(string model)
    {
        InSessionOnBMoved();
        _midSession = () => Gone(7002);
        using var servers = Servers();

        var (exit, said) = await Run($"/model {model}\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Equal([High], _spawned);
    }

    [Fact]
    public async Task AFTER_B_IS_STOPPED_FROM_OUTSIDE_ROLE_ON_B_IS_NOT_REFUSED()
    {
        InSessionOnBMoved();
        _midSession = () => Gone(7002);
        using var servers = Servers();

        var (exit, said) = await Run("/role onb\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
    }

    //the session's server died and c, whose profile names another port, now holds the session's port
    [Fact]
    public async Task A_MODEL_NOW_HOLDING_THE_SESSIONS_PORT_ARMS_WITH_NO_SWAP()
    {
        Config("model-b");
        Model("model-b", Low);
        Model("model-c", 41938);
        Up("model-b", Low, 7001);
        _low.PropsResponse = Props("model-b");
        Proc? c = null;
        _midSession = () => { Gone(7001); c = Up("model-c", Low, 7003); _low.PropsResponse = Props("model-c"); };
        using var servers = Servers();

        var (exit, said) = await Run("/model model-c\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Empty(_spawned);
        Assert.Equal(0, c!.Kills);
    }

    //a server gatto does not run at base_url, with no record, and the model's profile naming another port
    private void InSessionOnAServerNotOurs()
    {
        Config("model-b", baseUrl: Session);
        Model("model-b", Low);
        Role("onb", "model-b");
        _high.PropsResponse = Props("model-b");
    }

    [Fact]
    public async Task ROLE_ON_A_SERVER_GATTO_DOES_NOT_RUN_IS_NOT_REFUSED()
    {
        InSessionOnAServerNotOurs();
        using var servers = Servers();

        var (exit, said) = await Run("/role onb\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Empty(_spawned);
    }

    [Fact]
    public async Task RUN_AGENT_ON_A_SERVER_GATTO_DOES_NOT_RUN_IS_NOT_REFUSED()
    {
        InSessionOnAServerNotOurs();
        _high.Enqueue(new FakeResponse(Frames: [ToolCall("run_agent", """{"role":"onb","task":"look it up"}"""),
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n", "data: [DONE]\n\n"]));
        _high.Enqueue(Completion("child done"));
        _high.Enqueue(Completion("done"));
        using var servers = Servers();

        var (exit, _) = await Run("go\n/quit\n", "--yes");

        Assert.Equal(0, exit);
        var tool = _high.RequestBodies[^1].GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.Contains("child done", tool.GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ON_A_SESSION_ON_ITS_PROFILES_PORT_A_MODEL_THAT_IS_DOWN_SWAPS_AS_BEFORE()
    {
        Config("model-a");
        Model("model-a", Low);
        Model("model-b", Low);
        var a = Up("model-a", Low, 7001);
        _low.PropsResponse = Props("model-a");
        _holdBelowHigh = false;
        using var servers = Servers();

        var (exit, said) = await Run("/model model-b\n/quit\n");

        Assert.Equal(0, exit);
        Assert.Equal("", Refusals(said));
        Assert.Equal([Low], _spawned);
        Assert.Equal(1, a.Kills);
    }
}
