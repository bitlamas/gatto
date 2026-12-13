using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Sandbox;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

//runs of a set on a scripted model, with a home and a scratch parent of their own. the sandbox is the real one
[SupportedOSPlatform("windows")]
internal sealed class WorkRig : IDisposable
{
    private readonly ServedHome _served;
    private readonly DirectoryInfo _outer = Directory.CreateTempSubdirectory("gatto-runs-");

    public FakeChatClient Model { get; } = new();
    public string Home => _served.Home;
    public string Parent { get; }
    public Watched Screen { get; } = new();

    //what the runner reads of the server when a turn did not complete
    public Func<bool> Gone { get; set; } = () => false;

    public WorkRig(string folder = "home", string parent = "scratch")
    {
        _served = new ServedHome(folder: folder);
        Parent = Path.Combine(_outer.FullName, parent);
    }

    //keeps what a screen is told, in order
    internal sealed class Watched : IWorkScreen
    {
        public List<string> Told { get; } = [];
        public void Unreached(string line) => Told.Add("unreached " + line);
        public void Started(WorkTurn turn, int at, int total) => Told.Add($"{at + 1}/{total} {turn.Id}");
        public void Ended(IReadOnlyList<TurnRecord> turns, int at) => Told.Add($"{turns[at].Id} {turns[at].Outcome}");
    }

    public async Task<WorkRun> Run(IReadOnlyList<WorkTask> set, WorkOptions? options = null, Func<string, SandboxState>? scratch = null, CancellationToken ct = default, Func<WorkSetup, WorkSetup>? with = null)
    {
        var (started, model) = (new DateTimeOffset(2031, 5, 2, 10, 0, 0, TimeSpan.Zero), _served.Load());
        using var place = RunPlace.Make(Home, model.Id, started, Parent);
        var setup = new WorkSetup(place, Home, model, AuditionRunner.StampFor(model, null) with { Context = 60_000 }, started, options?.Seed ?? 1)
        {
            ServerGone = () => Gone(),
            Grace = TimeSpan.FromMilliseconds(60),
        };
        return await WorkRunner.RunSetAsync(Model, with?.Invoke(setup) ?? setup, Screen, ct, options, scratch, set);
    }

    //the roots a run left, none when it took its own away
    public string[] Left => Directory.Exists(Parent) ? Directory.GetDirectories(Parent) : [];
    public string[] Runs => Directory.Exists(Path.Combine(Home, "audition", "work")) ? Directory.GetDirectories(Path.Combine(Home, "audition", "work")) : [];

    //what stands in a folder of the run, by name
    public static string[] In(string run, string folder) => [.. new DirectoryInfo(Path.Combine(run, folder)).GetFileSystemInfos().Select(f => f.Name).Order(StringComparer.Ordinal)];

    private static int _calls;
    public static ToolCall Call(string tool, object arguments) => new($"c{Interlocked.Increment(ref _calls)}", tool, JsonSerializer.Serialize(arguments));
    public static ToolCall Shell(string command) => Call("shell", new { command });
    public static ToolCall Write(string path, string content) => Call("write_file", new { path, content });

    public void Calls(params ToolCall[] calls) => Model.EnqueueTurn([.. calls.Select(c => new StreamEvent.ToolCallReady(c)), new StreamEvent.Finished("tool_calls", new Usage(100, 10))]);
    public void Says(string text) => Model.EnqueueTurn(new StreamEvent.TextDelta(text), new StreamEvent.Finished("stop", new Usage(100, 10)));

    public void Dispose()
    {
        _served.Dispose();
        try { _outer.Delete(recursive: true); } catch { }
    }
}

//a task with nothing to find out, whose check answers what a test says
[SupportedOSPlatform("windows")]
internal sealed class StubTask(string id, int turns = 1, Func<int, string, WorkCheck>? check = null) : WorkTask
{
    public static readonly WorkCheck Holds = new(true, null, ["read"], []);
    public static WorkCheck Fails(string line, bool didNotRun = false) => new(false, line, ["read"], [], DidNotRun: didNotRun);

    //the turn of each check and how many messages it was given
    public List<(int Turn, int Messages)> Checks { get; } = [];
    public string? Work { get; private set; }
    public Action? OnArrange { get; init; }
    //a check that never looks at its token, like one that only reads files
    public bool Heedless { get; init; }

    public override string Id => id;
    public override IReadOnlyList<WorkTurn> Turns { get; } = [.. Enumerable.Range(0, turns).Select(i => new WorkTurn(i == 0 ? id : id + "b", "turn " + (i + 1)))];

    public override WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false)
    {
        Work = work;
        OnArrange?.Invoke();
        return new WorkInstance([.. Turns.Select(t => $"do {t.Id}")], new Dictionary<string, string> { ["word"] = "lorvane" }, 0);
    }

    public override Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work, IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct)
    {
        if (!Heedless) ct.ThrowIfCancellationRequested();
        Checks.Add((turn, turnMessages.Count));
        return Task.FromResult(check?.Invoke(turn, work) ?? Holds);
    }
}
