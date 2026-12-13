using System.Diagnostics;
using Gatto.Core;
using Gatto.Roles.Audition;
using Gatto.Roles.Models;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition;

//the half that finds or starts a server, which the check and the work audition share
public sealed class ServeAndRunTests : IDisposable
{
    private static readonly RunWords Check = new("gatto audition slow-model --lite", "the check");
    private static readonly RunWords Work = new("gatto audition slow-model", "the work audition");

    private readonly ServedHome _home = new();

    public void Dispose() => _home.Dispose();

    private Task<T> Run<T>(Func<Served, Task<T>> run, RunWords? words = null, CancellationToken ct = default, bool lookup = true, IProgress<AuditionProgress>? progress = null, TimeSpan? budget = null) =>
        AuditionRunner.ServeAndRunAsync(_home.Home, ServedHome.ModelId, words ?? Work, progress, ct, _home.Manager(lookup), budget ?? Waits.Bound,
            engineMarks: null, serveVoice: null, loadingWords: null, besideOthers: null, run);

    private static Task<int> Never(Served served) => throw new Xunit.Sdk.XunitException("nothing may run");

    //a server with nothing queued answers its health with an error, at once, where a closed port takes seconds to refuse
    private static int Loading(FakeOpenAiServer server) => new Uri(server.BaseUrl).Port;

    [Fact]
    public async Task THE_RUN_GETS_THE_SERVER_AND_A_STARTED_ONE_STOPS_AFTER_IT()
    {
        await using var server = new FakeOpenAiServer();
        for (var i = 0; i < 2; i++) server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        var port = new Uri(server.BaseUrl).Port;
        _home.Profile(port);
        var answer = await Run(served =>
        {
            Assert.Equal((ServedHome.ModelId, port, false), (served.Model.Id, served.Port, served.ServerGone));
            Assert.Equal(64, served.Sha256?.Length);
            Assert.Empty(served.Others);
            _home.Next.HasExited = true;
            Assert.True(served.ServerGone);
            _home.Next.HasExited = false;
            return Task.FromResult(7);
        });
        Assert.Equal(7, answer);
        Assert.Equal((1, 1), (_home.Spawned, _home.Next.KillCount));
    }

    [Fact]
    public async Task A_RUN_THAT_THROWS_STOPS_THE_SERVER_IT_STARTED_AND_LEAVES_ONE_IT_REUSED()
    {
        await using var server = new FakeOpenAiServer();
        for (var i = 0; i < 3; i++) server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        var port = new Uri(server.BaseUrl).Port;
        _home.Profile(port);
        await Assert.ThrowsAsync<InvalidTimeZoneException>(() => Run<int>(_ => throw new InvalidTimeZoneException()));
        Assert.Equal((1, 1), (_home.Spawned, _home.Next.KillCount));

        var own = _home.Plant(ServedHome.ModelId, 30660, port);
        await Assert.ThrowsAsync<InvalidTimeZoneException>(() => Run<int>(_ => throw new InvalidTimeZoneException()));
        Assert.Equal((1, 0), (_home.Spawned, own.KillCount));
    }

    //the work audition's token can fire, where the check hands in one that can't
    [Fact]
    public async Task A_STOP_BEFORE_THE_START_STARTS_NO_PROCESS()
    {
        using var stop = new CancellationTokenSource();
        //the file's hash is the last thing read before the start
        var progress = new Told(p => { if (p.Stage == AuditionStage.Note) stop.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Never, ct: stop.Token, progress: progress));
        Assert.Equal(0, _home.Spawned);
    }

    [Fact]
    public async Task A_STOP_WHILE_THE_SERVER_LOADS_LEAVES_NO_SERVER_OF_THIS_RUN()
    {
        using var stop = new CancellationTokenSource();
        _home.OnSpawn = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Never, ct: stop.Token));
        Assert.Equal((1, 1), (_home.Spawned, _home.Next.KillCount));
        Assert.False(File.Exists(ServeRecords.Record(_home.Home, ServedHome.ModelId)));
    }

    [Fact]
    public async Task EACH_INSTRUMENT_IS_NAMED_BESIDE_ANOTHER_SERVER()
    {
        _home.Plant("b-model", 30661, 9);
        foreach (var words in new[] { Check, Work })
        {
            var ex = await Assert.ThrowsAsync<GattoConfigException>(() => Run(Never, words));
            Assert.Equal($"b-model is the running server, so {words.Run} for 'slow-model' could not start one. Nothing was measured, and this says nothing about the model.", ex.Message);
        }
        Assert.Equal(0, _home.Spawned);
    }

    [Fact]
    public async Task A_SERVER_THAT_DIES_WHILE_LOADING_SAYS_THE_SAME_TO_BOTH()
    {
        await using var server = new FakeOpenAiServer();
        _home.Profile(Loading(server));
        ServeRecords.PlantLog(_home.Home, ServedHome.ModelId, "load_model: loading\nalloc of 21474836480 failed");
        foreach (var words in new[] { Check, Work })
        {
            var ex = await Assert.ThrowsAsync<AuditionRunner.AuditionStumbleException>(() => Run(Never, words, lookup: false));
            Assert.Equal(string.Join(Environment.NewLine,
                "the server for 'slow-model' exited while loading the model. Nothing was measured.", "",
                "the server's last 2 log lines:", "  load_model: loading", "  alloc of 21474836480 failed"), ex.Message);
            Assert.Equal(AuditionStumbleKind.ExitedWhileLoading, ex.Kind);
        }
    }

    //a server still loading at the end of the wait, one this run started and one it found
    [Fact]
    public async Task THE_ADVICE_AFTER_A_LONG_LOAD_SPELLS_THE_COMMAND_THAT_WAS_TYPED()
    {
        await using var server = new FakeOpenAiServer();
        var port = Loading(server);
        _home.Profile(port);
        foreach (var words in new[] { Check, Work })
        {
            _home.Next = new ServedHome.FakeProc { Pid = 30670 };
            var ours = await Assert.ThrowsAsync<GattoConfigException>(() => Run(Never, words, budget: TimeSpan.FromMilliseconds(50)));
            Assert.EndsWith($"ready, then run {words.Spelling}.", ours.Message, StringComparison.Ordinal);
            _home.Plant(ServedHome.ModelId, 30660, port);
            var found = await Assert.ThrowsAsync<GattoConfigException>(() => Run(Never, words, budget: TimeSpan.FromMilliseconds(50)));
            Assert.EndsWith($"then run {words.Spelling}.", found.Message, StringComparison.Ordinal);
            ServeRecords.Clear(_home.Home);
        }
    }

    //no manager is handed in, as in the product, so the one the shared half made has to reach the check's own failure. the server is a real process that Windows calls llama-server
    [Fact]
    public async Task THE_CHECK_NAMES_A_SERVER_THAT_STOPPED_WITH_NO_MANAGER_HANDED_IN()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), _home.Exe, overwrite: true);
        using var proc = Process.Start(new ProcessStartInfo(_home.Exe, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using var server = new FakeOpenAiServer();
            server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
            var port = new Uri(server.BaseUrl).Port;
            _home.Profile(port);
            ServeRecords.Plant(_home.Home, ServedHome.ModelId, $$"""{"pid":{{proc.Id}},"model":"slow-model","port":{{port}},"started":"2026-08-22T00:00:00Z"}""");
            ServeRecords.PlantLog(_home.Home, ServedHome.ModelId, "slot launch_slot_: id  0 | task 59 | processing task");
            var progress = new Told(p =>
            {
                if (p.Stage != AuditionStage.Started) return;
                proc.Kill();
                proc.WaitForExit();
            });
            var ex = await Assert.ThrowsAsync<AuditionRunner.AuditionStumbleException>(() => AuditionRunner.RunAsync(_home.Home, ServedHome.ModelId, progress, CancellationToken.None));
            Assert.Equal(AuditionStumbleKind.StoppedMidCheck, ex.Kind);
            Assert.Contains("task 59", ex.Message, StringComparison.Ordinal);
            Assert.Single(ex.LastLines);
        }
        finally { if (!proc.HasExited) proc.Kill(); }
    }

    [Theory]
    [InlineData(null, "low")]
    [InlineData(nameof(ThinkingLevel.High), "high")]
    [InlineData(nameof(ThinkingLevel.Max), "high")]
    public void THE_STAMP_NAMES_THE_LEVEL_THE_EFFORT_LANDED_ON(string? effort, string note)
    {
        _home.Profile(ServedHome.ClosedPort, """, "default_effort": "low", "thinking": { "low": { "a": 1 }, "high": { "a": 2 } }""");
        Assert.Equal(note, AuditionRunner.StampFor(_home.Load(), null, effort: effort is null ? null : Enum.Parse<ThinkingLevel>(effort)).ThinkingNote);
    }

    [Fact]
    public void A_MODEL_WITH_NO_LEVELS_KEEPS_ITS_NOTE_WHATEVER_WAS_ASKED() =>
        Assert.Equal("template default", AuditionRunner.StampFor(_home.Load(), null, effort: ThinkingLevel.High).ThinkingNote);

    private sealed class Told(Action<AuditionProgress> then) : IProgress<AuditionProgress>
    {
        public void Report(AuditionProgress value) => then(value);
    }
}
