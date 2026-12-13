using System.Runtime.Versioning;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

//one task's folder under the sandbox as the runner makes it, in a temp folder of its own that Dispose takes away
[SupportedOSPlatform("windows")]
internal sealed class ScratchTask : IToolContext, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-work-").FullName;

    public SandboxState State { get; }
    public string Root => Path.Combine(_root, "outer", "task");
    public string Outer => Path.Combine(_root, "outer");
    public string Work => Path.Combine(Root, "work");

    public string Cwd => Work;
    public string HomePath => Path.Combine(_root, "home");
    public IUserPrompter? Prompter => null;
    public SandboxState? Sandbox => State;
    public BackgroundTasks? Tasks { get; set; }

    //a script file runs whatever this machine's policy says, unless a test asks for another
    public ScratchTask(string policy = "Bypass", bool on = true)
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(HomePath);
        State = SandboxState.ForScratch(Root, new Dictionary<string, string> { ["PSExecutionPolicyPreference"] = policy });
        if (on) Assert.True(State.TurnOn("audition"), State.DidNotStart);
    }

    public CheckShell Shell(TimeSpan? bound = null, TimeProvider? clock = null) => new(State, Work, bound, clock);

    public void Write(string name, string text) => File.WriteAllText(Path.Combine(Work, name), text);

    public void Dispose()
    {
        State.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }
}
