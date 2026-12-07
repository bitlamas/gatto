using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Gatto.Cli.Setup;
using Gatto.Roles.Serve;
using Gatto.Terminal;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Setup;

//setup's held read, release and restore with several servers of ours up, over planted records and recorded spawns, so no process and no server is reached
public class SeveralServersSetupTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-several-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (Exception) { }
        GC.SuppressFinalize(this);
    }

    //a server until it is killed, with the model and port its start was given
    private sealed class Proc(int pid, string model, int port, bool killThrows = false) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public string Model => model;
        public int Port => port;
        public bool Killed { get; private set; }
        public bool HasExited => Killed;
        public string ProcessName => "llama-server";
        public void Kill()
        {
            if (killThrows) throw new InvalidOperationException("access is denied");
            Killed = true;
        }
    }

    private sealed class HealthUp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private readonly List<Proc> _procs = [];
    //ports something that is not ours listens on, which a start reads as held
    private readonly HashSet<int> _foreign = [];
    //models whose spawn throws, for a restore that goes on past a failure
    private readonly HashSet<string> _spawnFails = [];
    private readonly List<(string Model, int Port)> _spawned = [];

    private ServeManager Manager() => new(_home, Path.Combine(_home, "llama-server.exe"),
        spawn: Spawn,
        lookup: pid => _procs.FirstOrDefault(p => p.Pid == pid && !p.Killed),
        http: new HttpClient(new HealthUp()) { Timeout = Timeout.InfiniteTimeSpan },
        pollInterval: TimeSpan.FromMilliseconds(1), pollTimeout: TimeSpan.FromSeconds(5),
        listeners: () => new HashSet<int>(_foreign));

    private Proc Spawn(ProcessStartInfo psi)
    {
        var args = psi.ArgumentList.ToList();
        var model = Path.GetFileNameWithoutExtension(args[args.IndexOf("-m") + 1]);
        var port = int.Parse(args[args.IndexOf("--port") + 1], System.Globalization.CultureInfo.InvariantCulture);
        if (_spawnFails.Contains(model)) throw new InvalidOperationException("the engine would not start");
        _spawned.Add((model, port));
        var p = new Proc(6000 + _procs.Count, model, port);
        _procs.Add(p);
        return p;
    }

    private void Home(string? baseUrl = null)
    {
        File.WriteAllText(Path.Combine(_home, "llama-server.exe"), "");
        var local = baseUrl is null ? "{}" : $$"""{ "base_url": "{{baseUrl}}" }""";
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$"""{ "endpoints": { "local": {{local}} }, "default_endpoint": "local", "llama_server": {{JsonSerializer.Serialize(Path.Combine(_home, "llama-server.exe"))}} }""");
    }

    private void Model(string id, int port)
    {
        var gguf = Path.Combine(_home, id + ".gguf");
        File.WriteAllText(gguf, "");
        var dir = Path.Combine(_home, "models", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"),
            $$"""{ "files": [{ "path": {{JsonSerializer.Serialize(gguf)}}, "active": true }], "port": {{port}}, "context": 4096 }""");
    }

    private Proc Up(string model, int port, bool killThrows = false)
    {
        var p = new Proc(7000 + _procs.Count, model, port, killThrows);
        _procs.Add(p);
        ServeRecords.Plant(_home, model, $$"""{"pid":{{p.Pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"}""");
        return p;
    }

    private LiveSetupProbes Probes(TextWriter? afterWalk = null, bool rich = false) =>
        new(_home, GlyphSet.Unicode, notes: TextWriter.Null, rich: rich, managerFactory: Manager,
            readyBudget: TimeSpan.FromSeconds(5), afterWalk: afterWalk);

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void THE_HELD_READ_NAMES_EVERY_OTHER_SERVER_AND_IS_NULL_WITH_NONE()
    {
        Home();
        Model("a", 41801); Model("b", 41802); Model("c", 41803);
        using var probes = Probes();

        Assert.Null(probes.ServerHeldByAnother("a"));
        Up("c", 41803);
        Up("b", 41802);
        Assert.Equal(["b", "c"], probes.ServerHeldByAnother("a"));
        Assert.False(probes.UpBesideOthers("a"));

        Up("a", 41801);
        Assert.Equal(["b", "c"], probes.ServerHeldByAnother("a"));
        Assert.True(probes.UpBesideOthers("a"));
    }

    //the profiles name one port and the servers held two, so each comes back where it was and not where its profile says
    [Fact]
    public void A_RELEASE_STOPS_EVERY_OTHER_SERVER_AND_THE_EXIT_PUTS_EACH_BACK_ON_ITS_PORT_IN_ORDER()
    {
        Home();
        Model("a", 41801); Model("b", 41801); Model("c", 41801);
        var b = Up("b", 41802);
        var c = Up("c", 41801);

        using (var probes = Probes())
        {
            Assert.True(probes.ReleaseHeldServer("a"));
            Assert.True(b.Killed && c.Killed);
            Assert.Empty(_spawned);
        }

        Assert.Equal([("b", 41802), ("c", 41801)], _spawned);
    }

    [Fact]
    public void A_RELEASE_WHOSE_SECOND_STOP_FAILS_STILL_PUTS_THE_FIRST_BACK()
    {
        Home();
        Model("a", 41801); Model("b", 41802); Model("c", 41803);
        Up("b", 41802);
        Up("c", 41803, killThrows: true);

        using (var probes = Probes())
            Assert.False(probes.ReleaseHeldServer("a"));

        Assert.Equal([("b", 41802)], _spawned);
    }

    //a port taken while the check ran sends its server to a second pass, after every owed port is back, and it moves off both
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_RESTORE_WHOSE_PORT_WAS_TAKEN_STARTS_THE_OTHERS_FIRST_THEN_MOVES_IT(bool rich)
    {
        Home();
        Model("a", 41801); Model("b", 41801); Model("c", 41801);
        Up("b", 41802);
        Up("c", 41801);
        var said = new StringWriter();

        using (var probes = Probes(said, rich))
        {
            Assert.True(probes.ReleaseHeldServer("a"));
            _foreign.Add(41802);
        }

        Assert.Equal([("c", 41801), ("b", 41803)], _spawned);
        var text = said.ToString();
        Assert.Equal(1, Count(text, "putting b back"));
        Assert.Equal(1, Count(text, "port 41801 is held"));
        Assert.Contains("b takes 41803", text, StringComparison.Ordinal);
        Assert.Contains("b is back", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("b takes 41803", StringComparison.Ordinal) < text.IndexOf("b is back", StringComparison.Ordinal));
    }

    [Fact]
    public void A_RESTORE_WHOSE_START_FAILS_SAYS_SO_AND_PUTS_THE_NEXT_BACK()
    {
        Home();
        Model("a", 41801); Model("b", 41802); Model("c", 41803);
        Up("b", 41802);
        Up("c", 41803);
        var said = new StringWriter();

        using (var probes = Probes(said))
        {
            probes.ReleaseHeldServer("a");
            _spawnFails.Add("b");
        }

        Assert.Equal([("c", 41803)], _spawned);
        Assert.Contains("couldn't put b back, run gatto serve start b.", said.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WITH_ITS_OWN_SERVER_UP_A_RELEASE_STOPS_THE_OTHER_AND_LEAVES_ITS_OWN()
    {
        Home();
        Model("a", 41801); Model("b", 41802);
        var a = Up("a", 41801);
        var b = Up("b", 41802);

        using (var probes = Probes())
            Assert.True(probes.ReleaseHeldServer("a"));

        Assert.True(b.Killed);
        Assert.False(a.Killed);
    }

    //setup's check never reaches the runner beside another server of ours, the reason names it and nothing starts
    [Fact]
    public void THE_CHECK_OF_A_NEVER_RUNS_WHILE_B_IS_LIVE()
    {
        Home();
        Model("a", 41801); Model("b", 41802);
        Up("a", 41801);
        var b = Up("b", 41802);

        using var probes = Probes();
        Assert.Equal(["b"], probes.ServerHeldByAnother("a"));
        var check = probes.RunAudition("a", null);

        Assert.Equal(AuditionOutcome.CouldNotRun, check.Outcome);
        Assert.Equal("b is the running server", Assert.IsType<CheckStumble.Unavailable>(check.Stumble).Reason);
        Assert.Empty(_spawned);
        Assert.False(b.Killed);
    }

    //one walk checks a, then adds d: the wizard's own a is not a holder, a second release adds to the first, and d starts once a is gone
    [Fact]
    public void A_SECOND_MODEL_IN_ONE_WALK_KEEPS_THE_FIRST_RELEASE_AND_NEVER_HOLDS_THE_WIZARDS_OWN()
    {
        Home();
        Model("a", 41801); Model("b", 41802); Model("c", 41803); Model("d", 41804);
        Up("b", 41802);

        using (var probes = Probes())
        {
            Assert.True(probes.ReleaseHeldServer("a"));
            probes.ProveIt("a");
            var ours = _procs.Single(p => p.Model == "a");

            Up("c", 41803);
            Assert.Equal(["c"], probes.ServerHeldByAnother("d"));
            Assert.True(probes.ReleaseHeldServer("d"));
            Assert.False(ours.Killed);

            ours.Kill();
            probes.ProveIt("d");
        }

        Assert.Equal([("a", 41801), ("d", 41804), ("b", 41802), ("c", 41803)], _spawned);
        Assert.True(_procs.Single(p => p.Model == "d").Killed);
    }

    [Fact]
    public void THE_EXIT_STOPS_THE_SERVER_SETUP_STARTED_AND_NO_OTHER()
    {
        Home();
        Model("a", 41801); Model("c", 41803);

        using (var probes = Probes())
        {
            probes.ProveIt("a");
            Up("c", 41803);
        }

        Assert.True(_procs.Single(p => p.Model == "a").Killed);
        Assert.False(_procs.Single(p => p.Model == "c").Killed);
    }

    //the proof goes where the record says the server is, over local.base_url, when the start moved off a held port
    [Fact]
    public void A_START_THAT_MOVED_ITS_PORT_IS_PROVED_AT_ITS_RECORDS_PORT()
    {
        Home(baseUrl: "http://127.0.0.1:41811");
        Model("a", 41811);
        _foreign.Add(41811);

        using var probes = Probes();
        var proof = probes.ProveIt("a");

        Assert.Equal([("a", 41812)], _spawned);
        Assert.Contains("127.0.0.1:41812", proof.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1:41811", proof.Detail, StringComparison.Ordinal);
    }
}
