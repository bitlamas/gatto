using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Sandbox;
using Gatto.Core.Session;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Roles.Models;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

//a run from the command's side: what refuses it, the server it starts, and the client it asks with
[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class WorkRunnerTests : IDisposable
{
    private readonly ServedHome _home = new();
    private readonly DirectoryInfo _parent = Directory.CreateTempSubdirectory("gatto-parent-");
    private readonly string? _session = Environment.GetEnvironmentVariable(SessionIdentity.IdVariable);

    //the suite can itself run inside a session
    public WorkRunnerTests() => Environment.SetEnvironmentVariable(SessionIdentity.IdVariable, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionIdentity.IdVariable, _session);
        _home.Dispose();
        RunPlace.Remove(_parent.FullName);
    }

    private Task<WorkRun> Run(string? word = ServedHome.ModelId, CancellationToken ct = default, bool lookup = true, Func<string, SandboxState>? scratch = null, ThinkingLevel? effort = null, IWorkScreen? screen = null) =>
        WorkRunner.RunAsync(_home.Home, word, effort, screen, progress: null, ct, new WorkOptions(Seed: 4120, ScratchParent: _parent.FullName), _home.Manager(lookup), Waits.Bound, scratch: scratch);

    private void NothingIsLeft()
    {
        var runs = Path.Combine(_home.Home, "audition", "work");
        Assert.True(!Directory.Exists(runs) || Directory.GetFileSystemEntries(runs).Length == 0);
        Assert.Empty(_parent.GetFileSystemInfos());
    }

    private static string Frame(object delta, string? finish = null) => $"data: {JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = finish } } })}\n\n";
    private static FakeResponse Says(string text) => new(Frames: [Frame(new { content = text }), Frame(new { }, "stop"), "data: [DONE]\n\n"]);
    private static FakeResponse Runs(string command) => new(Frames:
    [
        Frame(new { tool_calls = new[] { new { index = 0, id = "c1", type = "function", function = new { name = "shell", arguments = JsonSerializer.Serialize(new { command }) } } } }),
        Frame(new { }, "tool_calls"), "data: [DONE]\n\n",
    ]);

    //a start asks the server's health twice before the run gets it
    private static void Healthy(FakeOpenAiServer server)
    {
        for (var i = 0; i < 2; i++) server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
    }

    private sealed class OnTurn(Action<string> then) : IWorkScreen
    {
        public void Unreached(string line) => throw new Xunit.Sdk.XunitException(line);
        public void Started(WorkTurn turn, int at, int total) => then(turn.Id);
        public void Ended(IReadOnlyList<TurnRecord> turns, int at) { }
    }

    [Fact]
    public async Task THE_SET_IS_ASKED_THE_WAY_A_SESSION_ASKS()
    {
        File.WriteAllBytes(Path.Combine(_home.Home, ServedHome.Weights), SpecialTokenEscapeTests.Vocab(["hello", "<think>"], [1, 4]));
        var server = new FakeOpenAiServer { PropsResponse = new FakeResponse(Body: """{"default_generation_settings":{"n_ctx":40960}}""") };
        Healthy(server);
        _home.Profile(new Uri(server.BaseUrl).Port, """, "api_key": "a-made-up-key", "device": "slot 2", "thinking": { "low": { "a": 1 }, "high": { "a": 2 } }""");
        server.Enqueue(Runs("'<think>'"));
        foreach (var _ in new[] { "W1", "W2", "W3" }) server.Enqueue(Says("I can't tell."));

        //the server stops answering before the last task while its process lives
        JsonElement[] bodies = [];
        List<string?> keys = [];
        var run = await Run(effort: ThinkingLevel.High, screen: new OnTurn(id =>
        {
            //before the first turn the last request is the probe's
            keys.Add(server.LastAuthorization);
            if (id != "W4") return;
            bodies = [.. server.RequestBodies];
            server.DisposeAsync().AsTask().Wait();
        }));
        Assert.Equal(4, keys.Count);
        Assert.All(keys, k => Assert.Equal("Bearer a-made-up-key", k));
        Assert.Equal([WorkOutcome.NotDone, WorkOutcome.NotAsked, WorkOutcome.NotDone, WorkOutcome.NotDone, WorkOutcome.Failed], run.Record.Turns.Select(t => t.Outcome));
        Assert.Contains("Run gatto serve status, then gatto audition slow-model again", run.Record.Turns[4].Line, StringComparison.Ordinal);
        Assert.Equal((RunEnd.Completed, ""), (run.Record.End, run.LastLines));

        Assert.Equal(4, bodies.Length);
        Assert.All(bodies, b => Assert.True(b.GetProperty("return_progress").GetBoolean()));
        Assert.All(bodies, b => Assert.Equal(2, b.GetProperty("a").GetInt32()));
        //what a tool gave back can't be read as the model's own token
        var back = bodies[1].GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString();
        Assert.Contains(SpecialTokenEscapeTests.Broken("<think>"), back, StringComparison.Ordinal);

        Assert.Equal((40_960, "high", "slot 2"), (run.Record.Stamp.Context, run.Record.Effort, run.Record.Card));
        Assert.Equal((64, "high"), (run.Record.Stamp.Sha256!.Length, run.Record.Stamp.ThinkingNote));
        Assert.Equal((1, 1), (_home.Spawned, _home.Next.KillCount));
        Assert.Empty(_parent.GetFileSystemInfos());
        Assert.True(File.Exists(Path.Combine(_home.Home, "audition", "work", IndexPage.FileName)));
        Assert.Matches(@"^\d{4}-\d\d-\d\d-\d{6}-slow-model$", Path.GetFileName(run.Folder));
    }

    [Fact]
    public async Task A_SERVER_THAT_DIES_IN_A_TURN_ENDS_THE_RUN_WITH_ITS_LAST_LINES()
    {
        await using var server = new FakeOpenAiServer();
        Healthy(server);
        _home.Profile(new Uri(server.BaseUrl).Port);
        ServeRecords.PlantLog(_home.Home, ServedHome.ModelId, "slot 0: processing\nalloc of 21474836480 failed");
        server.Enqueue(new FakeResponse(Frames: [Frame(new { content = "I will " }), "never sent"], DropAfterFrames: 1));
        var run = await Run(word: null, screen: new OnTurn(_ => _home.Next.HasExited = true));
        Assert.Equal([WorkOutcome.Failed, WorkOutcome.NotRun, WorkOutcome.NotRun, WorkOutcome.NotRun, WorkOutcome.NotRun], run.Record.Turns.Select(t => t.Outcome));
        Assert.Equal(("the server stopped", RunEnd.ServerDied), (run.Record.Turns[0].Line, run.Record.End));
        Assert.Contains("alloc of 21474836480 failed", run.LastLines, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(run.Folder, ReportPage.FileName)));
    }

    [Fact]
    public async Task A_SERVER_THAT_DIES_WHILE_LOADING_LEAVES_NO_RUN()
    {
        await using var server = new FakeOpenAiServer();
        _home.Profile(new Uri(server.BaseUrl).Port);
        ServeRecords.PlantLog(_home.Home, ServedHome.ModelId, "load_model: loading\nalloc of 21474836480 failed");
        var ex = await Assert.ThrowsAsync<AuditionRunner.AuditionStumbleException>(() => Run(lookup: false));
        Assert.StartsWith("the server for 'slow-model' exited while loading the model. Nothing was measured.", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("  alloc of 21474836480 failed", ex.Message, StringComparison.Ordinal);
        NothingIsLeft();
    }

    [Fact]
    public async Task A_START_THAT_IS_REFUSED_LEAVES_NO_RUN()
    {
        _home.OnSpawn = () => throw new Win32Exception(5);
        await Assert.ThrowsAnyAsync<Exception>(() => Run());
        Assert.Equal(1, _home.Spawned);
        NothingIsLeft();
    }

    [Fact]
    public async Task A_STOP_WHILE_THE_SERVER_LOADS_LEAVES_NO_RUN()
    {
        using var stop = new CancellationTokenSource();
        _home.OnSpawn = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Assert.Equal(1, _home.Next.KillCount);
        NothingIsLeft();
    }

    [Fact]
    public async Task A_MODEL_THIS_MACHINE_DOES_NOT_SERVE_IS_REFUSED()
    {
        var refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run("vintor-3"));
        Assert.Equal("no model 'vintor-3' is in this home's models folder. The work audition measures a model this machine serves. Nothing was measured.", refused.Message);

        var config = Path.Combine(_home.Home, "gatto.json");
        File.WriteAllText(config, """{ "endpoints": { "lorvane": { "base_url": "https://lorvane.example/v1" } }, "default_endpoint": "lorvane", "default_model": "vintor-3" }""");
        refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run(null));
        Assert.Equal("the default model is the endpoint 'lorvane''s, and the work audition measures a model this machine serves. Name a local model: gatto audition <model>.", refused.Message);

        File.WriteAllText(config, """{ "endpoints": { "local": { "base_url": "http://127.0.0.1:1" } }, "default_endpoint": "local" }""");
        refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run(null));
        Assert.Equal("gatto audition <model>: no model given and no \"default_model\" set in gatto.json", refused.Message);
        Assert.Equal(0, _home.Spawned);
        Assert.False(Directory.Exists(Path.Combine(_home.Home, "audition")));
    }

    [Fact]
    public async Task A_RUN_INSIDE_A_SESSION_IS_REFUSED()
    {
        Environment.SetEnvironmentVariable(SessionIdentity.IdVariable, "lorvane");
        var refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run());
        Assert.Equal("gatto audition does not run from inside a gatto session. Run it in a terminal of its own. Nothing was measured.", refused.Message);
        Assert.Equal(0, _home.Spawned);
        Assert.False(Directory.Exists(Path.Combine(_home.Home, "audition")));
    }

    //found out before a file is hashed or a server starts
    [Fact]
    public async Task A_MACHINE_THAT_CANT_RUN_THE_TASKS_IS_REFUSED_BEFORE_ITS_SERVER()
    {
        var refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run(scratch: root => SandboxState.ForScratchPlantedBy(root, _ => throw new SandboxPlantException(root, new IOException("the volume keeps no label")))));
        Assert.EndsWith(" could not take the grant (the volume keeps no label). Nothing was measured.", refused.Message, StringComparison.Ordinal);
        NothingIsLeft();

        refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run(scratch: root => SandboxState.ForScratch(root, new Dictionary<string, string> { ["PSExecutionPolicyPreference"] = "Restricted" })));
        var lines = refused.Message.Split('\n');
        Assert.Equal("this machine's PowerShell did not run a script file, so the work audition cannot run. Nothing was measured.", lines[0]);
        Assert.StartsWith(Core.Tools.ShellTool.ExeName + ": ", lines[1], StringComparison.Ordinal);
        Assert.Contains("Process: Restricted", lines[2..]);
        NothingIsLeft();

        refused = await Assert.ThrowsAsync<GattoConfigException>(() => Run(scratch: _ => throw new Win32Exception(5, "the shell could not start")));
        Assert.Equal("the shell could not start. Nothing was measured.", refused.Message);
        NothingIsLeft();
        Assert.Equal(0, _home.Spawned);
    }
}
