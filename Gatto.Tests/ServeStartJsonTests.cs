using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Gatto.Cli;
using Gatto.Core.Session;
using Gatto.Roles.Serve;
using Gatto.Terminal;
using Gatto.Tests.Copy;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//serve start --detach --json driven through the router, each manager scripted so no process is started or killed
[Collection("e2e")]
public class ServeStartJsonTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-serve-start-json-").FullName;
    private readonly TextWriter _origErr = Console.Error;
    private readonly StringWriter _stderr = new();
    private readonly StringWriter _stdout = new();

    private const string TookB = "0.00.297.169 I llama_prepare_model_devices: using device Vulkan1 (Invented Card B) (unknown id) - 7000 MiB free\n";

    public ServeStartJsonTests()
    {
        Console.SetError(_stderr);
        WriteConfig("unicode");
        WriteProfile("a");
    }

    public void Dispose()
    {
        Console.SetError(_origErr);
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }   //best effort, a leftover temp folder must not fail the run
    }

    private sealed class FakeProc(int pid, bool exited = false, bool killFails = false) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool HasExited => exited;
        public string ProcessName => "llama-server";
        public void Kill() { if (killFails) throw new InvalidOperationException("access is denied"); }
    }

    //the health answer is scripted, a real request reaches whatever listens on that port
    private sealed class Health(bool up) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            up ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)) : throw new HttpRequestException("connection refused");
    }

    private sealed record Script(
        Func<ProcessStartInfo, ServeManager.IServeProcess>? Spawn = null,
        Func<int, ServeManager.IServeProcess?>? Lookup = null,
        bool Healthy = false,
        Func<string, IDisposable?>? TakeLock = null,
        Func<string, IReadOnlyList<string>?>? CardsOf = null,
        Func<string, string, string, string?>? DeviceFor = null,
        Func<Func<bool>, bool>? RetryRename = null,
        Func<IReadOnlySet<int>>? Listeners = null);

    private void WriteConfig(string glyphs) =>
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            """{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local","glyphs":""" + JsonSerializer.Serialize(glyphs)
            + ",\"llama_server\":" + JsonSerializer.Serialize(Engine()) + "}");

    private string Engine()
    {
        var exe = Path.Combine(_home, "llama-server.exe");
        File.WriteAllText(exe, "");
        return exe;
    }

    private void WriteProfile(string id, string extra = "")
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, "models", id)).FullName;
        File.WriteAllText(Path.Combine(dir, "profile.json"),
            """{"files":[{"path":"m.gguf","active":true}],"port":1300,"context":8192""" + extra + "}");
    }

    private int Run(Script s, params string[] argv)
    {
        using var scope = GattoApp.ManagerScope((home, binary) => new ServeManager(home, binary,
            spawn: s.Spawn ?? (_ => throw new Xunit.Sdk.XunitException("spawn must not be called")),
            lookup: s.Lookup ?? (_ => null),
            http: new HttpClient(new Health(s.Healthy)) { Timeout = Timeout.InfiniteTimeSpan },
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(60),
            deviceFor: s.DeviceFor, portHeld: _ => false, cardsOf: s.CardsOf, retryRename: s.RetryRename,
            listeners: s.Listeners, takeLock: s.TakeLock));
        var ctx = new CommandContext(_stdout, _home, false, null, Screen: new SyncSurface { Width = 80 }, Stamp: CorpusFacts.Stamp);
        return GattoApp.RunAsync(argv, ctx).GetAwaiter().GetResult();
    }

    private int Start(Script s) => Run(s, "serve", "start", "a", "--detach", "--json");

    private static Func<int, ServeManager.IServeProcess?> Only(FakeProc proc) => pid => pid == proc.Pid ? proc : null;

    //stdout is one object and nothing else, so a parser reads it whole
    private JsonElement TheObject()
    {
        var text = _stdout.ToString();
        Assert.Single(text.Split('\n'), l => l.Trim().Length > 0);
        Assert.DoesNotContain("loading", text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    //the first row ServeLines writes for a call on a plain surface with the unicode set, which is what the object must hold
    private static string RowOf(Action<ServeLines> say)
    {
        var w = new StringWriter();
        say(new ServeLines(new CliSurface(w, null, GlyphSet.Unicode), GlyphSet.Unicode));
        return w.ToString().Split('\n')[0].TrimEnd('\r');
    }

    private string LastErrLine() => _stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Last(l => l.Trim().Length > 0);

    //each start that fails, set up from nothing, with the row the object must hold and a fact that row states
    private (Script Script, string Row, string Fact) Failing(string which)
    {
        switch (which)
        {
            case "port-held":
                return (new Script(Listeners: () => Enumerable.Range(1300, 65535 - 1300 + 1).ToHashSet()),
                    RowOf(l => l.PortHeld("a", 1300)), "port 1300 in use");
            case "busy":
                return (new Script(TakeLock: _ => null), RowOf(l => l.StartBusy("a")), "another gatto is starting a server");
            case "already":
                ServeRecords.Plant(_home, "a", """{"pid":7001,"model":"a","port":1235,"started":"2026-09-15T12:00:00Z"}""");
                return (new Script(Lookup: Only(new FakeProc(7001))), RowOf(l => l.Refused("a", 7001)), "already serving a");
            case "died":
                var dead = new FakeProc(7777, exited: true);
                return (new Script(Spawn: _ => dead, Lookup: Only(dead)), RowOf(l => l.DiedFact()), "llama-server exited before it became ready");
            case "card-not-listed":
                WriteProfile("a", ""","device":"Invented Card A","extra_args":["-dev","Vulkan0"]""");
                return (new Script(CardsOf: _ => ["Invented Card B"], DeviceFor: (_, _, _) => null),
                    RowOf(l => l.CardNotListed("a", "Invented Card A", ["Invented Card B"], null)), "the engine lists no card named Invented Card A");
            case "record-not-written":
                var unrecorded = new FakeProc(7777);
                return (new Script(Spawn: _ => unrecorded, Lookup: Only(unrecorded), RetryRename: _ => false),
                    RowOf(l => l.RecordNotWritten("a")), "record could not be written");
            case "record-not-written-kill-fails":
                var stuck = new FakeProc(7777, killFails: true);
                return (new Script(Spawn: _ => stuck, Lookup: Only(stuck), RetryRename: _ => false),
                    RowOf(l => l.KillFailed(7777, "access is denied")), "couldn't stop pid 7777");
            case "wrong-device":
                WriteProfile("a", ""","device":"Invented Card A" """.TrimEnd());
                ServeRecords.PlantLog(_home, "a", TookB);
                var wrong = new FakeProc(7777);
                return (new Script(Spawn: _ => wrong, Lookup: Only(wrong), Healthy: true),
                    RowOf(l => l.WrongDevice("a", 7777, "Invented Card A", "Invented Card B", "Vulkan1")), "llama-server took Invented Card B");
            default:
                WriteProfile("a", ""","device":"Invented Card A" """.TrimEnd());
                ServeRecords.PlantLog(_home, "a", TookB);
                var held = new FakeProc(7777, killFails: true);
                return (new Script(Spawn: _ => held, Lookup: Only(held), Healthy: true),
                    RowOf(l => l.WrongDevice("a", 7777, "Invented Card A", "Invented Card B", "Vulkan1")), "llama-server took Invented Card B");
        }
    }

    //the first call that ended the start is the error, so a kill that fails after a wrong device does not replace it
    [Theory]
    [InlineData("port-held")]
    [InlineData("busy")]
    [InlineData("already")]
    [InlineData("died")]
    [InlineData("card-not-listed")]
    [InlineData("record-not-written")]
    [InlineData("record-not-written-kill-fails")]
    [InlineData("wrong-device")]
    [InlineData("wrong-device-kill-fails")]
    public void A_failing_start_writes_one_object_whose_error_is_its_first_row(string which)
    {
        var (script, row, fact) = Failing(which);

        Assert.Equal(1, Start(script));

        var o = TheObject();
        Assert.Equal("a", o.GetProperty("model").GetString());
        Assert.False(o.GetProperty("started").GetBoolean());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("port").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("pid").ValueKind);
        Assert.Equal(row, o.GetProperty("error").GetString());
        Assert.Contains(fact, row);
        Assert.Equal(SessionStore.SchemaVersion, o.GetProperty("schema_version").GetInt32());
    }

    //the object holds no tail, the lines are in the model's log
    [Fact]
    public void A_start_that_dies_holds_the_fact_without_the_pointer_to_the_tail()
    {
        Assert.Equal(1, Start(Failing("died").Script));

        Assert.Equal("llama-server exited before it became ready", TheObject().GetProperty("error").GetString());
    }

    //the object does not change with the console, so a plain home writes the unicode separator too
    [Theory]
    [InlineData("unicode")]
    [InlineData("ascii")]
    public void The_error_is_the_same_whatever_glyphs_the_home_names(string glyphs)
    {
        WriteConfig(glyphs);

        Assert.Equal(1, Start(new Script(TakeLock: _ => null)));

        Assert.Equal(RowOf(l => l.StartBusy("a")), TheObject().GetProperty("error").GetString());
    }

    [Fact]
    public void A_start_that_becomes_ready_writes_the_records_port_and_pid()
    {
        var proc = new FakeProc(7777);

        Assert.Equal(0, Start(new Script(Spawn: _ => proc, Lookup: Only(proc), Healthy: true)));

        var o = TheObject();
        Assert.True(o.GetProperty("started").GetBoolean());
        Assert.Equal(1300, o.GetProperty("port").GetInt32());
        Assert.Equal(7777, o.GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("error").ValueKind);
    }

    //the poll gave up while the child kept loading, which reports no port, so the record says which it took
    [Fact]
    public void A_start_left_loading_writes_started_and_the_records_port()
    {
        var proc = new FakeProc(7777);

        Assert.Equal(0, Start(new Script(Spawn: _ => proc, Lookup: Only(proc))));

        var o = TheObject();
        Assert.True(o.GetProperty("started").GetBoolean());
        Assert.Equal(1300, o.GetProperty("port").GetInt32());
        Assert.Equal(7777, o.GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("error").ValueKind);
    }

    [Fact]
    public void A_start_on_a_moved_port_writes_the_port_it_took()
    {
        var proc = new FakeProc(7777);

        Assert.Equal(0, Start(new Script(Spawn: _ => proc, Lookup: Only(proc), Healthy: true, Listeners: () => new HashSet<int> { 1300 })));

        Assert.Equal(1301, TheObject().GetProperty("port").GetInt32());
    }

    //the config error goes to stderr as without the flag, and the object holds the same words
    [Fact]
    public void A_profile_whose_engine_is_missing_writes_the_config_error_and_exits_2()
    {
        WriteProfile("a", $",\"llama_server\":{JsonSerializer.Serialize(Path.Combine(_home, "missing", "llama-server.exe"))}");

        Assert.Equal(2, Start(new Script()));

        var error = TheObject().GetProperty("error").GetString();
        Assert.StartsWith("model 'a' sets llama_server to", error);
        Assert.Equal(error, LastErrLine());
    }

    [Fact]
    public void A_config_that_will_not_load_writes_its_error_and_exits_2()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{");

        Assert.Equal(2, Start(new Script()));

        var o = TheObject();
        Assert.Equal("a", o.GetProperty("model").GetString());
        Assert.Equal(LastErrLine(), o.GetProperty("error").GetString());
    }

    //any other failure still reaches the backstop, which writes it to stderr and exits 1
    [Fact]
    public void A_start_whose_spawn_throws_writes_the_message_and_exits_1()
    {
        Assert.Equal(1, Start(new Script(Spawn: _ => throw new InvalidOperationException("the engine would not start"))));

        Assert.Equal("the engine would not start", TheObject().GetProperty("error").GetString());
        Assert.Equal("the engine would not start", LastErrLine());
    }

    [Fact]
    public void Json_on_a_foreground_start_is_a_usage_error_that_starts_nothing()
    {
        Assert.Equal(2, Run(new Script(), "serve", "start", "a", "--json"));

        Assert.Equal("", _stdout.ToString());
        Assert.StartsWith("--json on gatto serve start goes with --detach.", _stderr.ToString());
    }
}
