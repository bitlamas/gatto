using System.Text.Json;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition;

//a home with one model, and servers that are invented processes, as both instruments find them
internal sealed class ServedHome : IDisposable
{
    internal const string ModelId = "slow-model";
    internal const string Weights = "Some-Model-Q4_K_M.gguf";

    //nothing listens here on any platform
    internal const int ClosedPort = 1;

    private readonly string _root;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public string Home { get; }
    public string Exe => Path.Combine(Home, "llama-server.exe");

    //the processes that are alive, by pid, and what a start gives
    public Dictionary<int, FakeProc> Live { get; } = [];
    public FakeProc Next { get; set; } = new() { Pid = 30670 };
    public int Spawned { get; private set; }

    //run inside the start, with the process already alive
    public Action? OnSpawn { get; set; }

    internal sealed class FakeProc : ServeManager.IServeProcess
    {
        public int Pid { get; init; }
        public bool HasExited { get; set; }
        public string ProcessName => "llama-server";
        public int KillCount { get; private set; }

        public void Kill()
        {
            KillCount++;
            HasExited = true;
        }
    }

    public ServedHome(int port = ClosedPort, string more = "", string folder = "home")
    {
        _root = Directory.CreateTempSubdirectory("gatto-served-").FullName;
        Home = Path.Combine(_root, folder);
        Directory.CreateDirectory(Home);
        File.WriteAllText(Exe, "");
        File.WriteAllText(Path.Combine(Home, Weights), "");
        File.WriteAllText(Path.Combine(Home, "gatto.json"),
            $$"""{ "endpoints": { "local": { "base_url": "http://127.0.0.1:{{port}}" } }, "defaults": { "local": { "model": "{{ModelId}}" } }, "default_endpoint": "local", "llama_server": {{JsonSerializer.Serialize(Exe)}} }""");
        Profile(port, more);
    }

    //more is further keys of the profile, each with a comma before it
    public void Profile(int port, string more = "", string id = ModelId)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Home, "models", id)).FullName;
        File.WriteAllText(Path.Combine(folder, "profile.json"),
            $$"""{ "files": [{ "path": {{JsonSerializer.Serialize(Path.Combine(Home, Weights))}}, "active": true }], "port": {{port}}, "context": 4096{{more}} }""");
    }

    public Model Load() => Model.Load(Path.Combine(Home, "models"), ModelId);

    //a server already up, with its record
    public FakeProc Plant(string model, int pid, int port)
    {
        ServeRecords.Plant(Home, model, $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-08-22T00:00:00Z"}""");
        return Live[pid] = new FakeProc { Pid = pid };
    }

    //lookup false finds no process at all, which is a server that died once its start returned
    public ServeManager Manager(bool lookup = true) => new(Home, Exe,
        spawn: _ =>
        {
            Spawned++;
            Live[Next.Pid] = Next;
            OnSpawn?.Invoke();
            return Next;
        },
        lookup: pid => lookup && Live.TryGetValue(pid, out var p) && !p.HasExited ? p : null,
        http: _http, pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30));

    //a start asks the server's health twice before the run gets it
    public static void Healthy(FakeOpenAiServer server)
    {
        for (var i = 0; i < 2; i++) server.Enqueue(new FakeResponse(Status: 200, Body: "{}"));
    }

    //what a server streams, one piece at a time
    public static string Frame(object delta, string? finish = null) => $"data: {JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = finish } } })}\n\n";
    public static FakeResponse Says(string text) => new(Frames: [Frame(new { content = text }), Frame(new { }, "stop"), "data: [DONE]\n\n"]);

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
