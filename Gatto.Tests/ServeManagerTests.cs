using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gatto.Core;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;
using Gatto.Tests.Roles;

namespace Gatto.Tests;

public class ServeManagerTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-serve-").FullName;
    //untimed like every client, so each read is bounded by its own deadline and a test's client never undercuts the deadline it asserts through
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    private sealed class FakeProc : ServeManager.IServeProcess
    {
        public int Pid { get; init; } = 4242;
        private bool _exited;
        public bool HasExited
        {
            get { OnExitedRead?.Invoke(); return _exited; }
            set => _exited = value;
        }
        //runs at each read of HasExited, so a test can act between a start's write and its poll
        public Action? OnExitedRead { get; set; }
        public string ProcessName { get; init; } = "llama-server";
        public int? ExitCode { get; init; }
        public long? Created { get; init; }
        public int KillCount { get; private set; }
        public Exception? KillThrows { get; init; }
        public void Kill()
        {
            KillCount++;
            if (KillThrows is not null) throw KillThrows;
        }
    }

    //a server that dies under a foreground start keeps its record with the exit code, so status can say what happened
    [Fact]
    public async Task A_foreground_death_is_recorded_with_its_exit_code_and_status_reports_it()
    {
        ServeRecords.PlantLog(_home, "test-model", "an older detached server's last words\n");
        var proc = new FakeProc { Pid = 4322, HasExited = true, ExitCode = -1073741819 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));
        await mgr.StartAsync(ModelOn(1235), new RecordingServeListener(), CancellationToken.None, foreground: true);

        var heard = new RecordingServeListener();
        await mgr.StatusAsync(heard, 200, CancellationToken.None);

        var facts = heard.Facts("DiedOnStatus");
        Assert.Equal("test-model", facts[0]);
        Assert.Equal(4322, facts[1]);
        Assert.Equal(-1073741819, facts[2]);
        Assert.NotNull(facts[3]);
        Assert.Null(facts[4]);   //a foreground run writes no log, so the older server's tail must not be shown as this one's
        Assert.Equal(new ServeManager.DeadServer("test-model", 4322, -1073741819, (string)facts[3]!, 1235), mgr.Dead("test-model"));
    }

    //a detached server dies with nobody watching, so its code is unknown and its own log tail is what is left
    [Fact]
    public async Task A_detached_record_whose_pid_is_gone_reports_an_unknown_code_and_the_log_tail()
    {
        ServeRecords.Plant(_home, "test-model", """{"pid":5151,"model":"test-model","port":1235,"started":"2026-10-02T00:00:00Z","log":true}""");
        ServeRecords.PlantLog(_home, "test-model", "loading\nggml_vulkan: device lost\n");
        var mgr = new ServeManager(_home, FakeLlama(), NoSpawn, _ => null, _http,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));

        var heard = new RecordingServeListener();
        await mgr.StatusAsync(heard, 200, CancellationToken.None);

        var facts = heard.Facts("DiedOnStatus");
        Assert.Null(facts[2]);
        Assert.Equal(new[] { "loading", "ggml_vulkan: device lost" }, (IReadOnlyList<string>)facts[4]!);
    }

    //a model's record is named dead only once its pid is gone, and another model's id or no record says nothing
    [Fact]
    public void A_dead_server_is_named_only_for_its_own_model_and_only_when_its_pid_is_gone()
    {
        var live = new FakeProc { Pid = 6161 };
        WriteServeJson(6161, "test-model", 1235);
        var alive = new ServeManager(_home, FakeLlama(), NoSpawn, pid => pid == 6161 ? live : null, _http,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));
        Assert.Null(alive.Dead("test-model"));

        var gone = new ServeManager(_home, FakeLlama(), NoSpawn, _ => null, _http,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));
        Assert.Equal(new ServeManager.DeadServer("test-model", 6161, null, null, 1235), gone.Dead("test-model"));
        Assert.Null(gone.Dead("other-model"));

        File.Delete(ServeJson);
        Assert.Null(gone.Dead("test-model"));
    }

    private string ServeJson => Record("test-model");
    private string ServeLog => ServeRecords.Log(_home, "test-model");

    private string Record(string id) => ServeRecords.Record(_home, id);

    //the folder a direct spawn's log lives in, which a start makes before it spawns
    private string LogReady(ServeManager mgr)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ServeLog)!);
        mgr.SpawnLog = ServeLog;
        return ServeLog;
    }

    //an empty file is all File.Exists needs for the server path
    private string FakeLlama()
    {
        var p = Path.Combine(_home, "llama-server.exe");
        File.WriteAllText(p, "");
        return p;
    }

    private static Model ModelOn(int port) => new(
        "test-model",
        new ModelProfile([new ModelFile("m.gguf", null, true)], port, 8192, null, null, null, null, null, Array.Empty<string>()),
        null, null);

    //the same, with an optional model-scoped server binary override.
    private static Model ModelWithServer(int port, string? llamaServer) => new(
        "test-model",
        new ModelProfile([new ModelFile("m.gguf", null, true)], port, 8192, null, null, null, null, null, Array.Empty<string>(), null, llamaServer),
        null, null);

    private static Model KeyedModel(int port, string apiKey) => new(
        "test-model",
        new ModelProfile([new ModelFile("m.gguf", null, true)], port, 8192, null, null, null, null, null, Array.Empty<string>(),
            null, null, ApiKey: apiKey),
        null, null);

    private void WriteServeJson(int pid, string model, int port) =>
        ServeRecords.Plant(_home, model,
            $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-07-09T00:00:00Z"}""");

    private static Func<ProcessStartInfo, ServeManager.IServeProcess> NoSpawn =>
        _ => throw new Xunit.Sdk.XunitException("spawn must not be called");

    //the served id and the wanted id must be different strings, otherwise the fixture cannot fail
    [Fact]
    public void The_serving_question_answers_in_three_shapes_and_the_ids_are_different_strings()
    {
        var llama = FakeLlama();
        var proc = new FakeProc();                       //the fake reports pid 4242 and the name llama-server.
        ServeManager Manager() => new(_home, llama, NoSpawn,
            pid => pid == proc.Pid && !proc.HasExited ? proc : null,
            _http, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));

        Assert.Equal("idle", Describe(Manager().Serving("qwen-qwen3.6-35b-a3b")));

        WriteServeJson(proc.Pid, "qwen-qwen3.6-35b-a3b", 1235);
        Assert.Equal("this:qwen-qwen3.6-35b-a3b", Describe(Manager().Serving("qwen-qwen3.6-35b-a3b")));

        Assert.Equal("other:qwen-qwen3.6-35b-a3b", Describe(Manager().Serving("gemma-4-26b-a4b")));

        //model ids are compared case-sensitively, as everywhere else.
        Assert.Equal("other:qwen-qwen3.6-35b-a3b", Describe(Manager().Serving("Qwen-Qwen3.6-35B-A3B")));

        //a recorded pid that is no longer ours reads as idle, a stale record must not tell a caller a server is up
        proc.HasExited = true;
        Assert.Equal("idle", Describe(Manager().Serving("qwen-qwen3.6-35b-a3b")));
    }

    //the answer is read through Match, the state's only readable form, so the test drives the guard itself
    private static string Describe(ServingState state) => state.Match(
        idle: () => "idle",
        servingThis: r => $"this:{r.Model}",
        servingOther: up => "other:" + string.Join(",", up.Select(r => r.Model)));

    [Fact]
    public async Task Start_uses_model_llama_server_override_when_present()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));

        var forkBin = Path.Combine(_home, "poolside-llama-server.exe");
        File.WriteAllText(forkBin, "");

        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(),   //the global binary exists, but the override must be the one chosen.
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelWithServer(port, forkBin), new RecordingServeListener(), CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(forkBin, captured!.FileName);
    }

    [Fact]
    public async Task Start_passes_the_api_key_by_file_and_never_on_the_command_line()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));

        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(KeyedModel(port, "s3cr3t-value"), new RecordingServeListener(), CancellationToken.None);

        Assert.NotNull(captured);
        var argv = captured!.ArgumentList.ToList();
        Assert.DoesNotContain("s3cr3t-value", string.Join(" ", argv), StringComparison.Ordinal);
        Assert.DoesNotContain("--api-key", argv);
        Assert.Contains("--api-key-file", argv);

        var keyFile = argv[argv.IndexOf("--api-key-file") + 1];
        Assert.True(File.Exists(keyFile), "serve start must write the key file before spawning");
        Assert.Contains("s3cr3t-value", File.ReadAllText(keyFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_rewrites_the_key_file_each_time_so_it_never_goes_stale()
    {
        //the key file is derived from profile.json, a rotated key must not leave the old one on disk arming the server
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));

        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        ServeManager Mgr() => new(_home, FakeLlama(),
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await Mgr().StartAsync(KeyedModel(port, "old-key-that-is-long"), new RecordingServeListener(), CancellationToken.None);
        var keyFile = captured!.ArgumentList[captured.ArgumentList.IndexOf("--api-key-file") + 1];

        File.Delete(ServeJson);   //delete the record so the second start proceeds instead of refusing as already serving.
        await Mgr().StartAsync(KeyedModel(port, "new-key"), new RecordingServeListener(), CancellationToken.None);

        var written = File.ReadAllText(keyFile);
        Assert.Contains("new-key", written, StringComparison.Ordinal);
        Assert.DoesNotContain("old-key-that-is-long", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_without_an_api_key_writes_no_key_file_and_composes_no_flag()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));

        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelWithServer(port, null), new RecordingServeListener(), CancellationToken.None);

        Assert.DoesNotContain("--api-key-file", captured!.ArgumentList);
        Assert.False(File.Exists(Path.Combine(_home, "models", "test-model", "api-key.txt")));
    }

    [Fact]
    public async Task Start_falls_back_to_global_llama_server_when_model_has_no_override()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));

        var global = FakeLlama();
        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, global,
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelWithServer(port, null), new RecordingServeListener(), CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(global, captured!.FileName);
    }

    [Fact]
    public async Task Start_throws_config_error_naming_model_when_override_binary_missing()
    {
        var missing = Path.Combine(_home, "no-such-dir", "llama-server.exe");
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn,
            lookup: _ => null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<GattoConfigException>(
            () => mgr.StartAsync(ModelWithServer(1235, missing), new RecordingServeListener(), CancellationToken.None));
        Assert.Contains("test-model", ex.Message);
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public async Task Start_writes_serve_json_and_polls_to_ready()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));   //the health endpoint answers 200 once.

        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(port), heard, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(ServeJson));
        using var doc = JsonDocument.Parse(File.ReadAllText(ServeJson));
        Assert.Equal(7777, doc.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal("test-model", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(port, doc.RootElement.GetProperty("port").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("started").GetString()));
        Assert.Equal(port, heard.Facts("Ready")[1]);
    }

    [Fact]
    public async Task Start_detached_pins_utf8_no_bom_on_the_redirected_pipes()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));   //the health endpoint answers 200 once.

        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelOn(port), new RecordingServeListener(), CancellationToken.None);

        Assert.NotNull(captured);
        //the llama-server banner is UTF-8 and may hold CJK paths, so the read side must decode UTF-8 or the log garbles
        Assert.IsType<UTF8Encoding>(captured!.StandardOutputEncoding);
        Assert.IsType<UTF8Encoding>(captured.StandardErrorEncoding);
        //the encoding must have no preamble. a preamble would corrupt the first logged line.
        Assert.Empty(((UTF8Encoding)captured.StandardOutputEncoding!).GetPreamble());
        Assert.Empty(((UTF8Encoding)captured.StandardErrorEncoding!).GetPreamble());
    }

    [Fact]
    public async Task Start_foreground_leaves_pipe_encoding_unset()
    {
        //foreground inherits the console and redirects no pipes. setting an encoding then throws, so the manager must not set one.
        ProcessStartInfo? captured = null;
        var proc = new FakeProc { Pid = 4321, HasExited = false };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: psi => { captured = psi; return proc; },
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await mgr.StartAsync(ModelOn(1235), new RecordingServeListener(), cts.Token, foreground: true);

        Assert.NotNull(captured);
        Assert.Null(captured!.StandardOutputEncoding);
        Assert.Null(captured.StandardErrorEncoding);
    }

    [Fact]
    public async Task Start_foreground_stops_the_server_and_cleans_up_on_cancellation()
    {
        var proc = new FakeProc { Pid = 4321, HasExited = false };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        using var cts = new CancellationTokenSource();
        cts.Cancel();   //the cancellation stands in for ctrl+c arriving while attached.

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(1235), heard, cts.Token, foreground: true);

        Assert.Equal(0, exit);
        Assert.Equal(1, proc.KillCount);        //the server we started must be stopped exactly once.
        Assert.False(File.Exists(ServeJson));
        Assert.True(heard.Heard("Stopping"));
    }

    [Fact]
    public async Task Start_foreground_returns_nonzero_when_the_server_exits_on_its_own()
    {
        var proc = new FakeProc { Pid = 4322, HasExited = true };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(1235), heard, CancellationToken.None, foreground: true);

        Assert.Equal(1, exit);                  //a server that went down on its own gives a non-zero exit.
        Assert.Equal(0, proc.KillCount);        //there is nothing to kill, so kill must not be called.
        Assert.True(File.Exists(ServeJson));    //the record stays, holding how the server ended, for status and the session.
        Assert.True(heard.Heard("Exited"));
    }

    [Fact]
    public async Task A_foreground_death_reports_the_code_the_process_ended_on()
    {
        var proc = new FakeProc { Pid = 4322, HasExited = true, ExitCode = 3 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));
        var heard = new RecordingServeListener();
        await mgr.StartAsync(ModelOn(1235), heard, CancellationToken.None, foreground: true);
        Assert.Equal(3, heard.Facts("Exited")[1]);
    }

    //the process is gone and the port still has a listener, so the stop says so instead of a bare stopped
    [Fact]
    public void A_stop_whose_port_stays_held_reports_the_port()
    {
        var killed = new FakeProc { Pid = 6000 };
        var asked = 0;
        var mgr = new ServeManager(_home, FakeLlama(), spawn: NoSpawn, lookup: pid => pid == 6000 ? killed : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1),
            portHeld: port => { asked++; return port == 1235; }, portGrace: TimeSpan.FromMilliseconds(250));
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        var heard = new RecordingServeListener();

        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.Stopped, "p", 6000, null, 1235), mgr.Stop("p", heard));
        Assert.Equal(1235, heard.Facts("StoppedPortHeld")[2]);
        Assert.False(heard.Heard("Stopped"));
        Assert.True(asked > 1);
        Assert.False(File.Exists(Record("p")));
    }

    //a port that lets go inside the wait is an ordinary stop
    [Fact]
    public void A_stop_whose_port_clears_during_the_wait_is_a_plain_stop()
    {
        var killed = new FakeProc { Pid = 6000 };
        var asked = 0;
        var mgr = new ServeManager(_home, FakeLlama(), spawn: NoSpawn, lookup: pid => pid == 6000 ? killed : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1),
            portHeld: _ => ++asked < 3, portGrace: TimeSpan.FromSeconds(30));
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        var heard = new RecordingServeListener();

        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.Stopped, "p", 6000, null), mgr.Stop("p", heard));
        Assert.True(heard.Heard("Stopped"));
        Assert.False(heard.Heard("StoppedPortHeld"));
    }

    [Fact]
    public async Task Start_refused_when_pid_alive_and_ours()
    {
        WriteServeJson(pid: 5000, model: "test-model", port: 1235);
        var running = new FakeProc { Pid = 5000, ProcessName = "llama-server" };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn,
            lookup: pid => pid == 5000 ? running : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(1));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(9999), heard, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal(new object?[] { "test-model", 5000 }, heard.Facts("Refused"));
    }

    [Fact]
    public void Stop_kills_matching_llama_server_pid_and_cleans_up()
    {
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        var ours = new FakeProc { Pid = 6000, ProcessName = "llama-server" };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6000 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.Stopped, mgr.Stop("p", heard).Result);
        Assert.Equal(1, ours.KillCount);            //the matching process is killed exactly once.
        Assert.False(File.Exists(Record("p")));
    }

    [Fact]
    public void Stop_does_not_kill_recycled_notepad_pid()
    {
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        var notepad = new FakeProc { Pid = 6000, ProcessName = "notepad" };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6000 ? notepad : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.NotOurs, mgr.Stop("p", heard).Result);
        Assert.Equal(0, notepad.KillCount);
        Assert.False(File.Exists(Record("p")));       //the record is removed even though the process was not ours.
        Assert.Equal("notepad", heard.Facts("NotOurs")[1]);
    }

    [Fact]
    public void Stop_kill_failure_keeps_the_record_and_reports_the_reason()
    {
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        var ours = new FakeProc
        {
            Pid = 6000,
            ProcessName = "llama-server",
            KillThrows = new InvalidOperationException("access denied"),
        };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6000 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.KillFailed, mgr.Stop("p", heard).Result);
        Assert.Equal(1, ours.KillCount);
        Assert.True(File.Exists(Record("p")));   //the record stays because the server is still alive.
        //the event words are the oracle here, this pins the event and the reason it gave
        Assert.Equal("access denied", heard.Facts("KillFailed")[1]);
        Assert.False(heard.Heard("Stopped"));
    }

    [Fact]
    public void Stop_cleans_up_a_stale_record_when_the_process_is_gone()
    {
        WriteServeJson(pid: 4000, model: "p", port: 1235);

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.Stale, mgr.Stop("p", heard).Result);
        Assert.False(File.Exists(Record("p")));
    }

    //only the pid and the port are load-bearing, a missing descriptive field must not null the state

    [Fact]
    public void A_record_with_only_a_pid_and_a_port_still_stops_the_server()
    {
        ServeRecords.Plant(_home, "p", """{"pid":4000,"port":1235}""");

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,   //the lookup reports the pid dead, so the stale-cleanup path runs.
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.Stale, mgr.Stop("p", heard).Result);
        Assert.False(heard.Heard("NotServingOnStop"));
        Assert.False(File.Exists(Record("p")));
    }

    [Fact]
    public void An_OLD_VOCABULARY_record_still_stops_the_server()
    {
        //the record may keep the retired pack key, the code must ignore it and still stop the server
        ServeRecords.Plant(_home, "p",
            """{"pid":4000,"pack":"qwen3.6-35b","port":1235,"started":"2026-07-09T00:00:00Z"}""");

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.Stale, mgr.Stop("p", heard).Result);
        Assert.False(heard.Heard("NotServingOnStop"));
        Assert.False(File.Exists(Record("p")));
    }

    [Fact]
    public void Stop_with_no_record_says_not_serving()
    {
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.NotServing, mgr.Stop("p", heard).Result);
        Assert.True(heard.Heard("NotServingOnStop"));
    }

    //the outcome names what the stop did, which an exit code of 0 for no record, a kill, a recycled pid and a dead pid cannot
    [Fact]
    public void Stop_reports_what_it_did_with_the_record_it_read()
    {
        var killed = new FakeProc { Pid = 6000 };
        var notepad = new FakeProc { Pid = 6004, ProcessName = "notepad" };
        var locked = new FakeProc { Pid = 6008, KillThrows = new InvalidOperationException("access denied") };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid switch { 6000 => killed, 6004 => notepad, 6008 => locked, _ => null },
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.NotServing, "p", null, null), mgr.Stop("p", NullServeListener.Instance));
        WriteServeJson(pid: 6000, model: "p", port: 1235);
        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.Stopped, "p", 6000, null), mgr.Stop("p", NullServeListener.Instance));
        WriteServeJson(pid: 6004, model: "p", port: 1235);
        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.NotOurs, "p", 6004, null), mgr.Stop("p", NullServeListener.Instance));
        WriteServeJson(pid: 4000, model: "p", port: 1235);
        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.Stale, "p", 4000, null), mgr.Stop("p", NullServeListener.Instance));
        WriteServeJson(pid: 6008, model: "p", port: 1235);
        Assert.Equal(new ServeManager.StopOutcome(ServeManager.StopResult.KillFailed, "p", 6008, "access denied"), mgr.Stop("p", NullServeListener.Instance));
        Assert.Equal((1, 0, 1), (killed.KillCount, notepad.KillCount, locked.KillCount));
    }

    [Fact]
    public void Stop_clears_a_corrupt_record_as_unreadable()
    {
        ServeRecords.Plant(_home, "p", "{ not json");

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => throw new Xunit.Sdk.XunitException("must not look up on corrupt state"),
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var heard = new RecordingServeListener();

        Assert.Equal(ServeManager.StopResult.Unreadable, mgr.Stop("p", heard).Result);
        Assert.True(heard.Heard("Unreadable"));
        Assert.False(File.Exists(Record("p")));
    }

    [Fact]
    public async Task Start_missing_llama_server_throws_config_error_before_spawn()
    {
        var missing = Path.Combine(_home, "does-not-exist.exe");
        var mgr = new ServeManager(_home, missing,
            spawn: NoSpawn,   //the error must come before spawn is reached.
            lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<GattoConfigException>(
            () => mgr.StartAsync(ModelOn(1235), new RecordingServeListener(), CancellationToken.None));
        Assert.Contains("llama_server", ex.Message);
        Assert.False(File.Exists(ServeJson));
    }

    [Fact]
    public async Task Start_empty_llama_server_throws_config_error()
    {
        var mgr = new ServeManager(_home, "",
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<GattoConfigException>(
            () => mgr.StartAsync(ModelOn(1235), new RecordingServeListener(), CancellationToken.None));
        Assert.Contains("llama_server", ex.Message);
    }

    [Fact]
    public async Task Start_timeout_with_live_process_says_still_loading_and_exits_zero()
    {
        //a free port with nothing listening never becomes healthy, and the fake process stays alive.
        var deadPort = FreePort();
        var proc = new FakeProc { Pid = 8888, HasExited = false };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromMilliseconds(60));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(deadPort), heard, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(heard.Heard("StillLoading"));
        Assert.True(File.Exists(ServeJson));
    }

    [Fact]
    public async Task Start_process_dies_prints_last_10_log_lines_and_exits_one()
    {
        //seed the log with twelve lines. the fake spawn never truncates it, but a real spawn does.
        var lines = Enumerable.Range(1, 12).Select(n => $"log line {n}").ToArray();
        ServeRecords.PlantLog(_home, "test-model", string.Join("\n", lines) + "\n");

        var deadPort = FreePort();
        var proc = new FakeProc { Pid = 9001, HasExited = true };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromMilliseconds(200));

        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(deadPort), heard, CancellationToken.None);

        Assert.Equal(1, exit);
        var tail = Assert.IsAssignableFrom<IReadOnlyList<string>>(heard.Facts("DiedDuringLoad")[1]);
        Assert.Equal("log line 12", tail[^1]);       //last line kept
        Assert.Equal("log line 3", tail[0]);         //10th from last kept
        Assert.DoesNotContain("log line 2", tail);   //11th from last is not
        Assert.False(File.Exists(ServeJson));
    }

    //a missing log and an empty log are different symptoms, so the missing one must name the foreground rule
    [Fact]
    public async Task A_missing_serve_log_says_so_and_names_the_foreground_rule()
    {
        Assert.False(File.Exists(ServeLog));   //the log is never written in the foreground shape.

        var deadPort = FreePort();
        var proc = new FakeProc { Pid = 9001, HasExited = true };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc, lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(200));

        var heard = new RecordingServeListener();
        await mgr.StartAsync(ModelOn(deadPort), heard, CancellationToken.None);

        Assert.True((bool)heard.Facts("DiedDuringLoad")[2]!);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(heard.Facts("DiedDuringLoad")[1]));
    }

    //an existing log with no lines must report empty, or it collapses into the missing wording
    [Fact]
    public async Task An_empty_serve_log_still_reports_empty_not_missing()
    {
        ServeRecords.PlantLog(_home, "test-model", "");

        var deadPort = FreePort();
        var proc = new FakeProc { Pid = 9002, HasExited = true };
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc, lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(200));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        await mgr.StartAsync(ModelOn(deadPort), heard, CancellationToken.None);

        Assert.False((bool)heard.Facts("DiedDuringLoad")[2]!);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(heard.Facts("DiedDuringLoad")[1]));
    }

    [Fact]
    public async Task Start_cancelled_mid_poll_leaves_child_running_and_exits_zero()
    {
        var deadPort = FreePort();   //a free port with nothing listening never turns healthy.
        var proc = new FakeProc { Pid = 8080, HasExited = false };
        using var cts = new CancellationTokenSource();
        cts.Cancel();   //the token is already cancelled before the first poll.

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null,
            http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10),
            pollTimeout: TimeSpan.FromSeconds(3));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(deadPort), heard, cts.Token);

        Assert.Equal(0, exit);                       //cancellation must exit zero, it is not a failure
        Assert.True(heard.Heard("StillLoading"));
        Assert.True(File.Exists(ServeJson));         //the record must stay in place after cancellation.
        Assert.Equal(0, proc.KillCount);             //the child must be left running.
    }

    [Fact]
    public async Task Status_not_serving_says_how_to_start()
    {
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StatusAsync(heard, 200, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(heard.Heard("NotServingOnStatus"));
    }

    [Fact]
    public async Task Status_running_reports_model_port_and_health()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        WriteServeJson(pid: 6000, model: "live-model", port: port);
        var ours = new FakeProc { Pid = 6000, ProcessName = "llama-server" };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6000 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var output = new StringWriter();
        var heard = new RecordingServeListener();
        var exit = await mgr.StatusAsync(heard, 200, CancellationToken.None);

        Assert.Equal(0, exit);
        var row = Assert.Single((IReadOnlyList<ServerRow>)heard.Facts("Servers")[0]!);
        Assert.Equal(new ServerRow("live-model", null, port, 6000, ServerState.Up), row);
    }

    [Fact]
    public async Task Status_json_not_serving_emits_an_empty_list()
    {
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var output = new StringWriter();
        var exit = await mgr.StatusJsonAsync(output, CancellationToken.None);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement;
        Assert.Equal(0, root.GetProperty("servers").GetArrayLength());
        Assert.False(root.TryGetProperty("model_id", out _));
        Assert.True(root.TryGetProperty("schema_version", out _));
        //human prose must not leak into the json-only path.
        Assert.DoesNotContain("run 'gatto serve start", output.ToString());
    }

    [Fact]
    public async Task Status_json_running_probes_props_and_reports_model_match()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        var modelPath = Path.Combine(_home, "m.gguf");
        var modelPathJson = JsonSerializer.Serialize(modelPath);
        server.PropsResponse = new FakeResponse(Status: 200, Body:
            "{\"model_path\":" + modelPathJson + ",\"default_generation_settings\":{\"n_ctx\":8192}}");
        WriteServeJson(pid: 6100, model: "live-model", port: port);
        var ours = new FakeProc { Pid = 6100, ProcessName = "llama-server" };

        //create a model on disk whose model_path matches the probed one (matches_model reads true only then)
        var modelDir = Path.Combine(_home, "models", "live-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            "{\"files\":[{\"path\":" + modelPathJson + ",\"active\":true}],\"port\":" + port + ",\"context\":8192}");

        //the assertions read the probe's answer, so its deadline is long, or the suite's load turns them into a race
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6100 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1),
            probeDeadline: TimeSpan.FromSeconds(30));

        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));   //the health read says up, so the probe runs
        var output = new StringWriter();
        var exit = await mgr.StatusJsonAsync(output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(server.PropsCalled);
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement.GetProperty("servers")[0];
        Assert.Equal(modelPath, root.GetProperty("model_path").GetString());
        Assert.Equal(8192, root.GetProperty("n_ctx").GetInt32());
        Assert.Equal("live-model", root.GetProperty("model_id").GetString());
        Assert.True(root.GetProperty("matches_model").GetBoolean());
        Assert.Null(server.LastAuthorization);   //a keyless model must invent no credential.
    }

    [Fact]
    public async Task Status_json_sends_the_models_api_key_on_the_props_probe()
    {
        //the model must load before the probe, its profile api_key is the only credential this probe site has
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        var modelPath = Path.Combine(_home, "m.gguf");
        var modelPathJson = JsonSerializer.Serialize(modelPath);
        server.PropsResponse = new FakeResponse(Status: 200, Body:
            "{\"model_path\":" + modelPathJson + ",\"default_generation_settings\":{\"n_ctx\":8192}}");
        WriteServeJson(pid: 6400, model: "keyed-model", port: port);
        var ours = new FakeProc { Pid = 6400, ProcessName = "llama-server" };

        var modelDir = Path.Combine(_home, "models", "keyed-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            "{\"files\":[{\"path\":" + modelPathJson + ",\"active\":true}],\"port\":" + port
            + ",\"context\":8192,\"api_key\":\"s3cr3t-value\"}");

        //the assertions read the probe's answer, so its deadline is long, or the suite's load turns them into a race
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6400 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1),
            probeDeadline: TimeSpan.FromSeconds(30));

        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));   //the health read says up, so the probe runs
        var output = new StringWriter();
        var exit = await mgr.StatusJsonAsync(output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.True(server.PropsCalled);
        Assert.Equal("Bearer s3cr3t-value", server.LastAuthorization);
        Assert.True(JsonDocument.Parse(output.ToString()).RootElement.GetProperty("servers")[0].GetProperty("matches_model").GetBoolean());
        Assert.DoesNotContain("s3cr3t-value", output.ToString());   //the key must never appear in the output.
    }

    [Fact]
    public async Task Status_json_model_removed_since_serving_started_leaves_matches_model_unknown()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.PropsResponse = new FakeResponse(Status: 200, Body: """{"model_path":"C:\\m.gguf"}""");
        WriteServeJson(pid: 6200, model: "vanished-model", port: port);   //the model folder does not exist on disk.
        var ours = new FakeProc { Pid = 6200, ProcessName = "llama-server" };

        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: pid => pid == 6200 ? ours : null,
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));   //the health read says up, so the probe runs
        var output = new StringWriter();
        var exit = await mgr.StatusJsonAsync(output, CancellationToken.None);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement.GetProperty("servers")[0];
        Assert.Equal("vanished-model", root.GetProperty("model_id").GetString());   //the reported id stays the recorded one.
        Assert.Equal(JsonValueKind.Null, root.GetProperty("matches_model").ValueKind);   //null is how the json reports an unknown match
    }

    [Fact]
    public async Task Status_json_stale_pid_surfaces_the_recorded_model_id_not_all_null()
    {
        WriteServeJson(pid: 6300, model: "stale-model", port: 1234);
        var mgr = new ServeManager(_home, FakeLlama(),
            spawn: NoSpawn, lookup: _ => null,   //the lookup reports the pid gone, so the state is stale.
            http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(1));

        var output = new StringWriter();
        var exit = await mgr.StatusJsonAsync(output, CancellationToken.None);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement.GetProperty("servers")[0];
        Assert.Equal("stale-model", root.GetProperty("model_id").GetString());              //a stale pid still reports the id from the record
        Assert.Equal(JsonValueKind.Null, root.GetProperty("model_path").ValueKind);       //the probe is skipped while the pid is stale
        Assert.Equal(JsonValueKind.Null, root.GetProperty("matches_model").ValueKind);     //null is the unverified signal.
        Assert.Equal("dead", root.GetProperty("state").GetString());
        Assert.True(doc.RootElement.TryGetProperty("schema_version", out _));
    }

    //the log opens before the spawn, so a failed open cannot strand a server with no record
    [Fact]
    public void DefaultSpawn_survives_a_log_that_cannot_be_opened()
    {
        var mgr = new ServeManager(_home, FakeLlama());
        //hold the log open exclusively, so DefaultSpawn's own FileStream.Create fails
        using var lockStream = new FileStream(LogReady(mgr), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var psi = new ProcessStartInfo { FileName = Path.Combine(_home, "definitely-not-an-exe.exe"), RedirectStandardOutput = true };

        //the exception type is the oracle, only Process.Start throws Win32Exception
        Assert.Throws<System.ComponentModel.Win32Exception>(() => mgr.DefaultSpawn(psi));
    }

    //a detached server writes its log itself and outlives the gatto that started it, so the child gets the path and gatto keeps no handle
    [Fact]
    public void A_detached_spawn_hands_the_server_its_log_file_fresh_and_holds_no_handle()
    {
        ServeRecords.PlantLog(_home, "test-model", "the last server's lines");
        var mgr = new ServeManager(_home, FakeLlama());
        LogReady(mgr);
        var cmd = OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe" : "/bin/sh";
        //the rem swallows the appended flag and sh takes it as an argument of its script, so the child stays alive while the handle is checked
        var psi = new ProcessStartInfo { FileName = cmd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in OperatingSystem.IsWindows() ? new[] { "/c", "ping", "-n", "60", "127.0.0.1", "&", "rem" } : ["-c", "sleep 60"]) psi.ArgumentList.Add(a);

        var proc = mgr.DefaultSpawn(psi);
        try
        {
            Assert.False(proc.HasExited);
            Assert.Equal(["--log-file", ServeLog], psi.ArgumentList.TakeLast(2));
            Assert.Equal(0, new FileInfo(ServeLog).Length);
            //the exclusive open succeeds only when no handle holds the file
            using var check = new FileStream(ServeLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            try { proc.Kill(); } catch { }
        }
    }

    //a log gatto cannot create leaves the flag off, so the server never fights a file it cannot have
    [Fact]
    public void A_log_that_cannot_be_created_gives_the_server_no_log_flag()
    {
        var mgr = new ServeManager(_home, FakeLlama());
        using var lockStream = new FileStream(LogReady(mgr), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var psi = new ProcessStartInfo { FileName = Path.Combine(_home, "definitely-not-an-exe.exe"), RedirectStandardOutput = true };

        Assert.Throws<System.ComponentModel.Win32Exception>(() => mgr.DefaultSpawn(psi));
        Assert.DoesNotContain("--log-file", psi.ArgumentList);
    }

    [Fact]
    public void DefaultSpawn_process_start_failure_disposes_the_log_stream()
    {
        var mgr = new ServeManager(_home, FakeLlama());
        LogReady(mgr);
        //setting a redirect selects the detached spawn path
        var psi = new ProcessStartInfo { FileName = Path.Combine(_home, "definitely-not-an-exe.exe"), RedirectStandardOutput = true };

        Assert.ThrowsAny<Exception>(() => mgr.DefaultSpawn(psi));

        //dispose the log stream when Process.Start throws, the reopen proves no handle leaked
        using var check = new FileStream(ServeLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    //a TextWriter on a human path would put sentences in Gatto.Roles, where no theme exists
    [Fact]
    public void NO_HUMAN_PATH_IN_SERVEMANAGER_TAKES_A_TEXTWRITER()
    {
        var taking = typeof(ServeManager)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => m.GetParameters().Any(a => typeof(TextWriter).IsAssignableFrom(a.ParameterType)))
            .Select(m => m.Name)
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        //the StatusJsonAsync writer feeds a parser and never reaches a screen
        Assert.Equal(["StatusJsonAsync"], taking);
    }

    private ServeManager Reader(Func<int, ServeManager.IServeProcess?> lookup) =>
        new(_home, FakeLlama(), NoSpawn, lookup, _http, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));

    private static Func<int, ServeManager.IServeProcess?> Alive(params int[] pids) =>
        pid => pids.Contains(pid) ? new FakeProc { Pid = pid } : null;

    //one order for every table, question and restore, whatever order the files were written in
    [Fact]
    public void Two_records_read_back_as_two_sorted_by_id()
    {
        WriteServeJson(pid: 7002, model: "b", port: 1236);
        WriteServeJson(pid: 7001, model: "a", port: 1235);

        var running = Reader(Alive(7001, 7002)).Running();

        Assert.Equal(["a", "b"], running.Select(r => r.Model));
        Assert.Equal([1235, 1236], running.Select(r => r.Port));
    }

    //a record that names no model is named by its file
    [Fact]
    public void A_record_without_a_model_is_named_by_its_file()
    {
        ServeRecords.Plant(_home, "b", """{"pid":7002,"port":1236}""");

        Assert.Equal("b", Assert.Single(Reader(Alive(7002)).Running()).Model);
    }

    //a record that does not parse never hides the others and never fails the read
    [Fact]
    public void An_unparseable_record_is_skipped_and_the_others_are_returned()
    {
        ServeRecords.Plant(_home, "a", "{ not json");
        WriteServeJson(pid: 7002, model: "b", port: 1236);

        Assert.Equal("b", Assert.Single(Reader(Alive(7002)).Running()).Model);
    }

    //the lock, a half-written temp file and the logs folder sit beside the records and are never one
    [Fact]
    public void The_lock_a_temp_file_and_the_logs_folder_are_not_read_as_records()
    {
        var record = $$"""{"pid":7001,"model":"x","port":1235}""";
        ServeRecords.Plant(_home, "a", """{"pid":7002,"model":"a","port":1236}""");
        File.WriteAllText(Path.Combine(_home, "servers", "start.lock"), record);
        File.WriteAllText(Path.Combine(_home, "servers", "7001.tmp"), record);
        ServeRecords.PlantLog(_home, "a", "");
        File.WriteAllText(Path.Combine(_home, "servers", "logs", "x.json"), record);

        Assert.Equal("a", Assert.Single(Reader(Alive(7001, 7002)).Running()).Model);
    }

    //a pid the system handed to a newer process is not the recorded server, so nothing kills it
    [Fact]
    public void A_pid_alive_under_another_creation_time_is_gone_and_its_stop_kills_nothing()
    {
        ServeRecords.Plant(_home, "a", """{"pid":7001,"model":"a","port":1235,"created":100}""");
        var newer = new FakeProc { Pid = 7001, Created = 200 };
        var mgr = Reader(pid => pid == 7001 ? newer : null);

        Assert.Empty(mgr.Running());
        Assert.Equal(ServeManager.StopResult.Stale, mgr.Stop("a", NullServeListener.Instance).Result);
        Assert.Equal(0, newer.KillCount);
    }

    //a creation time that cannot be read fails closed, never ours
    [Fact]
    public void A_recorded_creation_time_against_an_unreadable_one_is_gone()
    {
        ServeRecords.Plant(_home, "a", """{"pid":7001,"model":"a","port":1235,"created":100}""");
        var unread = new FakeProc { Pid = 7001, Created = null };

        Assert.Empty(Reader(pid => pid == 7001 ? unread : null).Running());
    }

    //the same pid and the same creation time is the recorded server
    [Fact]
    public void A_matching_creation_time_is_the_recorded_server()
    {
        ServeRecords.Plant(_home, "a", """{"pid":7001,"model":"a","port":1235,"created":100}""");
        var same = new FakeProc { Pid = 7001, Created = 100 };

        Assert.Equal("a", Assert.Single(Reader(pid => pid == 7001 ? same : null).Running()).Model);
    }

    //a start's cleanup takes only its own record, never one a newer start wrote over it
    [Fact]
    public async Task A_cleanup_by_a_start_whose_pid_is_not_the_records_leaves_the_record()
    {
        var newer = $$"""{"pid":7003,"model":"test-model","port":1235,"started":"2026-07-09T00:00:00Z"}""";
        var proc = new FakeProc { Pid = 9001, HasExited = true };
        proc.OnExitedRead = () =>
        {
            proc.OnExitedRead = null;
            File.WriteAllText(ServeJson, newer);
        };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc, lookup: _ => null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(200));

        var heard = new RecordingServeListener();
        await mgr.StartAsync(ModelOn(FreePort()), heard, CancellationToken.None);

        Assert.True(heard.Heard("DiedDuringLoad"));
        Assert.Equal(newer, File.ReadAllText(ServeJson));
    }

    //the start makes the logs folder before its spawn opens the log, so a fresh home loses no log
    [Fact]
    public async Task A_start_on_a_home_with_no_servers_folder_writes_its_log_under_servers_logs()
    {
        var cmd = OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe" : "/bin/sh";
        ServeManager? mgr = null;
        mgr = new ServeManager(_home, FakeLlama(),
            spawn: psi =>
            {
                psi.FileName = cmd;
                psi.ArgumentList.Clear();
                foreach (var a in OperatingSystem.IsWindows() ? new[] { "/c", "rem" } : ["-c", "exit 0"]) psi.ArgumentList.Add(a);
                return mgr!.DefaultSpawn(psi);
            },
            lookup: _ => null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(10));
        Assert.False(Directory.Exists(Path.Combine(_home, "servers")));

        var heard = new RecordingServeListener();
        await mgr.StartAsync(ModelOn(FreePort()), heard, CancellationToken.None);

        Assert.True(File.Exists(ServeLog));
        Assert.False(heard.Heard("PumpFault"));
    }

    //a dead record of the model is the old start's, and the new start's record replaces it
    [Fact]
    public async Task A_start_over_a_dead_record_of_its_model_overwrites_it()
    {
        WriteServeJson(pid: 4000, model: "test-model", port: 1235);
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await mgr.StartAsync(ModelOn(FreePort()), new RecordingServeListener(), cts.Token);

        using var doc = JsonDocument.Parse(File.ReadAllText(ServeJson));
        Assert.Equal(7777, doc.RootElement.GetProperty("pid").GetInt32());
    }

    //a server no stop can find must not be left running, so a record that never writes takes its child down
    [Fact]
    public async Task A_first_rename_refused_on_every_try_stops_the_child_and_leaves_no_record()
    {
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3),
            retryRename: _ => false);

        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(FreePort()), heard, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal(1, proc.KillCount);
        Assert.Equal("test-model", heard.Facts("RecordNotWritten")[0]);
        Assert.False(File.Exists(ServeJson));
        Assert.Empty(Directory.GetFiles(Path.Combine(_home, "servers"), "*.tmp"));
    }

    //the rename is retried with the waits a test replaces, and a reader that lets go in time loses no record
    [Fact]
    public void The_retry_tries_again_after_a_refusal_and_stops_at_its_count()
    {
        var calls = 0;
        Assert.True(ServeManager.Retry(() => ++calls == 3, tries: 3, gap: TimeSpan.Zero));
        Assert.Equal(3, calls);

        calls = 0;
        Assert.False(ServeManager.Retry(() => { calls++; return false; }, tries: 3, gap: TimeSpan.Zero));
        Assert.Equal(4, calls);
    }

    private const string DeviceLog = "load_tensors: using device Vulkan1 (Invented Card 9000) (0000:03:00.0) - 16000 MiB free\n";

    //a card name is not worth a server, so a refused device write leaves the server up
    [Fact]
    public async Task A_device_write_whose_rename_is_refused_leaves_the_server_running()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        ServeRecords.PlantLog(_home, "test-model", DeviceLog);
        var proc = new FakeProc { Pid = 7777 };
        var writes = 0;
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3),
            retryRename: attempt => ++writes == 1 && attempt());

        var heard = new RecordingServeListener();
        var exit = await mgr.StartAsync(ModelOn(port), heard, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(2, writes);
        Assert.Equal(0, proc.KillCount);
        Assert.True(heard.Heard("Ready"));
        Assert.False(JsonDocument.Parse(File.ReadAllText(ServeJson)).RootElement.TryGetProperty("device", out _));
    }

    //the card the engine took is recorded whether or not the profile names one
    [Fact]
    public async Task A_ready_start_records_the_card_its_log_names()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        ServeRecords.PlantLog(_home, "test-model", DeviceLog);
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelOn(port), new RecordingServeListener(), CancellationToken.None);

        Assert.Equal("Invented Card 9000", JsonDocument.Parse(File.ReadAllText(ServeJson)).RootElement.GetProperty("device").GetString());
    }

    //a record serve stop deleted is never written back by the start that wrote it first
    [Fact]
    public async Task A_device_write_after_the_record_was_deleted_writes_nothing()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        ServeRecords.PlantLog(_home, "test-model", DeviceLog);
        server.OnNextRequest = () => File.Delete(ServeJson);
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelOn(port), new RecordingServeListener(), CancellationToken.None);

        Assert.False(File.Exists(ServeJson));
    }

    //the single record of earlier versions sits inert in the home, no read takes it and no stop acts on it
    [Fact]
    public void An_old_serve_json_and_serve_log_in_the_home_change_no_answer()
    {
        File.WriteAllText(Path.Combine(_home, "serve.json"), """{"pid":7001,"model":"a","port":1235}""");
        File.WriteAllText(Path.Combine(_home, "serve.log"), DeviceLog);
        var live = new FakeProc { Pid = 7001 };
        var mgr = Reader(pid => pid == 7001 ? live : null);

        Assert.Empty(mgr.Running());
        Assert.Null(mgr.Dead("a"));
        Assert.Empty(mgr.StopAll(NullServeListener.Instance));
        Assert.Equal(0, live.KillCount);
        Assert.True(File.Exists(Path.Combine(_home, "serve.json")));
    }

    private static Model Named(string id, int port, string? device = null, params string[] extraArgs) => new(
        id,
        new ModelProfile([new ModelFile("m.gguf", null, true)], port, 8192, null, null, null, null, null, extraArgs, Device: device),
        null, null);

    //a start that keeps the argv it spawned with and hands back a child that already exited, so a foreground start returns at once
    private ServeManager Starter(List<string> argv, Func<int, ServeManager.IServeProcess?> lookup,
        Func<IReadOnlySet<int>>? listeners = null, Func<string, string, string, string?>? deviceFor = null) =>
        new(_home, FakeLlama(), spawn: psi => { argv.AddRange(psi.ArgumentList); return new FakeProc { Pid = 7100, HasExited = true }; },
            lookup: lookup, http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3),
            deviceFor: deviceFor ?? ((_, _, _) => null), listeners: listeners);

    private static string After(List<string> argv, string flag) => argv[argv.IndexOf(flag) + 1];

    private int RecordedPort(string id) => JsonDocument.Parse(File.ReadAllText(Record(id))).RootElement.GetProperty("port").GetInt32();

    private string StartLock => Path.Combine(_home, "servers", "start.lock");

    //a live record of another model holds its port, so the start takes the next one and says so
    [Fact]
    public async Task A_start_beside_a_live_record_on_its_port_moves_to_the_next_port()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        var argv = new List<string>();
        var heard = new RecordingServeListener();

        await Starter(argv, Alive(7001)).StartAsync(Named("b", 1235), heard, CancellationToken.None, foreground: true);

        Assert.Equal("1236", After(argv, "--port"));
        Assert.Equal(1236, RecordedPort("b"));
        Assert.Equal(new object?[] { "b", 1235, 1236 }, heard.Facts("PortMoved"));
        Assert.False(File.Exists(StartLock));
    }

    //a listener that is no server of ours holds its port the same way, and the machine is read once per start
    [Fact]
    public async Task A_listener_holds_its_port_and_is_read_once_per_start()
    {
        var argv = new List<string>();
        var reads = 0;
        var heard = new RecordingServeListener();

        await Starter(argv, _ => null, listeners: () => { reads++; return new HashSet<int> { 1235, 1236 }; })
            .StartAsync(Named("b", 1235), heard, CancellationToken.None, foreground: true);

        Assert.Equal("1237", After(argv, "--port"));
        Assert.Equal(1237, RecordedPort("b"));
        Assert.Equal(new object?[] { "b", 1235, 1237 }, heard.Facts("PortMoved"));
        Assert.Equal(1, reads);
    }

    //the move is the start's alone, the profile keeps the port the user wrote
    [Fact]
    public async Task A_moved_start_leaves_the_profile_byte_for_byte()
    {
        var dir = Path.Combine(_home, "models", "b");
        Directory.CreateDirectory(dir);
        var profile = Path.Combine(dir, "profile.json");
        File.WriteAllText(profile, """{"files": [{"path": "m.gguf", "active": true}], "port": 1235, "context": 8192}""");
        var before = File.ReadAllBytes(profile);
        var argv = new List<string>();

        await Starter(argv, _ => null, listeners: () => new HashSet<int> { 1235 })
            .StartAsync(Model.Load(Path.Combine(_home, "models"), "b"), new RecordingServeListener(), CancellationToken.None, foreground: true);

        Assert.Equal("1236", After(argv, "--port"));
        Assert.Equal(before, File.ReadAllBytes(profile));
    }

    //the port is placed into the argv the listing returned, so a card the listing moved stays moved
    [Fact]
    public async Task A_start_whose_card_and_port_both_moved_spawns_with_both()
    {
        var argv = new List<string>();

        await Starter(argv, _ => null, listeners: () => new HashSet<int> { 1235 }, deviceFor: (_, _, _) => "Vulkan1")
            .StartAsync(Named("b", 1235, "Invented Card B", "-dev", "Vulkan0"), new RecordingServeListener(), CancellationToken.None, foreground: true);

        Assert.Equal("Vulkan1", After(argv, "-dev"));
        Assert.Equal("1236", After(argv, "--port"));
    }

    //a start given a port takes it or nothing, it never moves
    [Fact]
    public async Task A_start_given_a_held_port_reports_it_and_spawns_nothing()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        var mgr = new ServeManager(_home, FakeLlama(), NoSpawn, Alive(7001), _http,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(3), deviceFor: (_, _, _) => null);
        var heard = new RecordingServeListener();

        var exit = await mgr.StartAsync(Named("b", 1300), heard, CancellationToken.None, foreground: true, onPort: 1235);

        Assert.Equal(1, exit);
        Assert.Equal(new object?[] { "b", 1235 }, heard.Facts("PortHeld"));
        Assert.False(File.Exists(Record("b")));
        Assert.False(heard.Heard("PortMoved"));
    }

    //a free port given to the start is taken over the profile's own, with no move reported
    [Fact]
    public async Task A_start_given_a_free_port_takes_it_over_the_profiles()
    {
        var argv = new List<string>();
        var heard = new RecordingServeListener();

        await Starter(argv, _ => null).StartAsync(Named("b", 1300), heard, CancellationToken.None, foreground: true, onPort: 1236);

        Assert.Equal("1236", After(argv, "--port"));
        Assert.Equal(1236, RecordedPort("b"));
        Assert.False(heard.Heard("PortMoved"));
    }

    //65535 is a port like any other, and there is nowhere to move above it
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_port_is_taken_when_free_and_held_above_it(bool held)
    {
        var argv = new List<string>();
        var heard = new RecordingServeListener();

        var exit = await Starter(argv, _ => null, listeners: () => held ? new HashSet<int> { 65535 } : new HashSet<int>())
            .StartAsync(Named("b", 65535), heard, CancellationToken.None, foreground: true);

        if (held)
        {
            Assert.Equal(1, exit);
            Assert.Empty(argv);
            Assert.Equal(new object?[] { "b", 65535 }, heard.Facts("PortHeld"));
        }
        else
        {
            Assert.Equal("65535", After(argv, "--port"));
            Assert.False(heard.Heard("PortHeld"));
        }
    }

    //a live server refuses a second start of its own model and none of another's
    [Fact]
    public async Task A_start_of_a_live_model_is_refused_and_a_start_of_another_is_not()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        var argv = new List<string>();
        var mgr = Starter(argv, Alive(7001));
        var heard = new RecordingServeListener();

        Assert.Equal(1, await mgr.StartAsync(Named("a", 1235), heard, CancellationToken.None, foreground: true));
        Assert.Equal(new object?[] { "a", 7001 }, heard.Facts("Refused"));
        Assert.Empty(argv);

        await mgr.StartAsync(Named("b", 1300), new RecordingServeListener(), CancellationToken.None, foreground: true);
        Assert.Equal("1300", After(argv, "--port"));
    }

    //answers every health read as still loading and tells the test a read arrived, so no request leaves the process
    private sealed class Loading : HttpMessageHandler
    {
        public ManualResetEventSlim Arrived { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Arrived.Set();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }

    //a server that loads holds no lock, so another model starts beside it while its wait runs
    [Fact]
    public async Task A_detached_start_waiting_for_ready_does_not_hold_the_lock()
    {
        var loading = new FakeProc { Pid = 7200 };
        var handler = new Loading();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var first = new ServeManager(_home, FakeLlama(), spawn: _ => loading,
            lookup: pid => pid == loading.Pid ? loading : null, http: http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(60));
        using var cts = new CancellationTokenSource();
        var heardFirst = new RecordingServeListener();
        var waiting = Task.Run(() => first.StartAsync(Named("a", 1235), heardFirst, cts.Token));
        try
        {
            Assert.True(handler.Arrived.Wait(TimeSpan.FromSeconds(30)), "the first start never polled");
            Assert.False(File.Exists(StartLock));

            var argv = new List<string>();
            await Starter(argv, pid => pid == loading.Pid ? loading : null)
                .StartAsync(Named("b", 1300), new RecordingServeListener(), CancellationToken.None, foreground: true);
            Assert.Equal("1300", After(argv, "--port"));
        }
        finally { cts.Cancel(); }

        Assert.Equal(0, await waiting);
        Assert.True(heardFirst.Heard("StillLoading"));
    }

    //the lock without the helper's wait, so a test of a held lock answers at once
    private static IDisposable? Unwaited(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    //one start at a time per home: a start asked while another holds the lock reports busy and spawns nothing
    [Fact]
    public async Task A_start_while_another_holds_the_lock_reports_busy_and_spawns_nothing()
    {
        using var spawned = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        var spawns = 0;
        var holder = new ServeManager(_home, FakeLlama(),
            spawn: _ => { Interlocked.Increment(ref spawns); spawned.Set(); gate.Wait(); return new FakeProc { Pid = 7300, HasExited = true }; },
            lookup: _ => null, http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3),
            takeLock: Unwaited);
        var asker = new ServeManager(_home, FakeLlama(),
            spawn: _ => { Interlocked.Increment(ref spawns); return new FakeProc { Pid = 7301, HasExited = true }; },
            lookup: _ => null, http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3),
            takeLock: Unwaited);

        //the spawn is synchronous and blocks on the gate, so the holding start runs on its own thread
        var holding = Task.Run(() => holder.StartAsync(Named("a", 1235), new RecordingServeListener(), CancellationToken.None, foreground: true));
        var heard = new RecordingServeListener();
        int exit;
        try
        {
            Assert.True(spawned.Wait(TimeSpan.FromSeconds(30)), "the holding start never spawned");
            exit = await asker.StartAsync(Named("b", 1300), heard, CancellationToken.None, foreground: true);
        }
        finally { gate.Set(); }
        await holding;

        Assert.Equal(1, exit);
        Assert.Equal(new object?[] { "b" }, heard.Facts("StartBusy"));
        Assert.Equal(1, spawns);
        Assert.False(File.Exists(StartLock));
    }

    //the model asked about is found among several, and a list of others travels when it is not among them
    [Fact]
    public void Serving_finds_the_model_among_several_and_names_every_other()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        WriteServeJson(pid: 7002, model: "b", port: 1236);
        WriteServeJson(pid: 7003, model: "c", port: 1237);

        Assert.Equal("this:a", Describe(Reader(Alive(7001, 7002)).Serving("a")));
        Assert.Equal("other:b,c", Describe(Reader(Alive(7002, 7003)).Serving("a")));
        Assert.Equal(1236, Reader(Alive(7002)).OnPort(1236)?.Port);
        Assert.Null(Reader(Alive(7002)).OnPort(1235));
    }

    [Fact]
    public void Running_leaves_out_a_dead_record()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        WriteServeJson(pid: 7002, model: "b", port: 1236);

        var mgr = Reader(Alive(7002));

        Assert.Equal(["b"], mgr.Running().Select(r => r.Model));
        Assert.Null(mgr.Running("a"));
        Assert.Equal(1235, mgr.Dead("a")?.Port);
    }

    //a stop names one model, and the server beside it keeps running with its record
    [Fact]
    public void A_stop_of_one_model_kills_its_pid_and_leaves_the_other()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        WriteServeJson(pid: 7002, model: "b", port: 1236);
        var a = new FakeProc { Pid = 7001 };
        var b = new FakeProc { Pid = 7002 };
        var mgr = Reader(pid => pid == 7001 ? a : pid == 7002 ? b : null);

        var outcome = mgr.Stop("a", new RecordingServeListener());

        Assert.Equal(ServeManager.StopResult.Stopped, outcome.Result);
        Assert.Equal(1, a.KillCount);
        Assert.Equal(0, b.KillCount);
        Assert.False(File.Exists(Record("a")));
        Assert.True(File.Exists(Record("b")));
    }

    //a stop reads the record alone, so a model whose folder is gone can still be stopped
    [Fact]
    public void A_stop_needs_no_profile()
    {
        WriteServeJson(pid: 7002, model: "b", port: 1236);
        var b = new FakeProc { Pid = 7002 };

        var outcome = Reader(pid => pid == 7002 ? b : null).Stop("b", new RecordingServeListener());

        Assert.False(Directory.Exists(Path.Combine(_home, "models", "b")));
        Assert.Equal(ServeManager.StopResult.Stopped, outcome.Result);
        Assert.Equal(1, b.KillCount);
    }

    //a word that climbs out of servers is refused before any file is read, so nothing outside is stopped or deleted
    [Fact]
    public void A_stop_of_a_climbing_id_touches_nothing_outside_servers()
    {
        var outside = Path.Combine(_home, "x.json");
        File.WriteAllText(outside, """{"pid":7001,"model":"x","port":1235}""");
        var x = new FakeProc { Pid = 7001 };

        Assert.Throws<GattoConfigException>(() => Reader(pid => pid == 7001 ? x : null).Stop("../x", new RecordingServeListener()));

        Assert.True(File.Exists(outside));
        Assert.Equal(0, x.KillCount);
    }

    //a record that does not parse names no process, so its stop deletes the file and kills nothing
    [Fact]
    public void A_stop_of_an_unreadable_record_deletes_it_and_kills_nothing()
    {
        ServeRecords.Plant(_home, "bad", "{ not json");
        var any = new FakeProc { Pid = 4242 };

        var outcome = Reader(_ => any).Stop("bad", new RecordingServeListener());

        Assert.Equal(ServeManager.StopResult.Unreadable, outcome.Result);
        Assert.False(File.Exists(Record("bad")));
        Assert.Equal(0, any.KillCount);
    }

    //one outcome per record in the records' order, and every record is gone after
    [Fact]
    public void A_stop_of_all_answers_once_per_record_and_clears_dead_and_unreadable_ones()
    {
        WriteServeJson(pid: 7001, model: "a", port: 1235);
        WriteServeJson(pid: 7002, model: "b", port: 1236);
        ServeRecords.Plant(_home, "c", "{ not json");
        var a = new FakeProc { Pid = 7001 };

        var outcomes = Reader(pid => pid == 7001 ? a : null).StopAll(new RecordingServeListener());

        Assert.Equal([ServeManager.StopResult.Stopped, ServeManager.StopResult.Stale, ServeManager.StopResult.Unreadable],
            outcomes.Select(o => o.Result));
        Assert.Equal(1, a.KillCount);
        Assert.Empty(Directory.GetFiles(Path.Combine(_home, "servers"), "*.json"));
    }

    //a live server's port wins over the profile's, since a start may have moved it
    [Fact]
    public void The_address_of_a_model_is_its_records_port_over_its_profiles()
    {
        WriteServeJson(pid: 7001, model: "test-model", port: 1236);

        Assert.Equal(1236, Reader(Alive(7001)).AddressOf(ModelOn(1235)));
        Assert.Equal(1235, Reader(_ => null).AddressOf(ModelOn(1235)));
    }

    //the wait on a model whose record is gone has nothing left to wait for, and a live one that does not answer is still loading
    [Fact]
    public async Task The_wait_on_a_model_with_no_record_is_a_death_and_on_a_silent_live_one_is_loading()
    {
        Assert.Equal(ServerReadiness.Died,
            await Reader(_ => null).AwaitReadyAsync("test-model", TimeSpan.Zero, null, CancellationToken.None));

        WriteServeJson(pid: 7001, model: "test-model", port: 1235);
        using var http = new HttpClient(new Loading()) { Timeout = Timeout.InfiniteTimeSpan };
        var mgr = new ServeManager(_home, FakeLlama(), NoSpawn, Alive(7001), http,
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));

        Assert.Equal(ServerReadiness.StillLoading,
            await mgr.AwaitReadyAsync("test-model", TimeSpan.Zero, null, CancellationToken.None));
    }

    private const string TookB = "0.00.297.169 I llama_prepare_model_devices: using device Vulkan1 (Invented Card B) (unknown id) - 7000 MiB free\n";

    //the engine's line puts the card in the record of a profile that names none, so the table has a card for it
    [Fact]
    public async Task The_card_the_log_names_is_recorded_for_a_profile_that_names_none()
    {
        await using var server = new FakeOpenAiServer();
        var port = new Uri(server.BaseUrl).Port;
        server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
        ServeRecords.PlantLog(_home, "test-model", TookB);
        var proc = new FakeProc { Pid = 7777 };
        var mgr = new ServeManager(_home, FakeLlama(), spawn: _ => proc,
            lookup: pid => pid == proc.Pid ? proc : null, http: _http,
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromSeconds(3));

        await mgr.StartAsync(ModelOn(port), new RecordingServeListener(), CancellationToken.None);

        Assert.Null(ModelOn(port).Profile.Device);
        Assert.Equal("Invented Card B", mgr.Running("test-model")?.Device);
    }
}
