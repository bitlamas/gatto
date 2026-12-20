using System.Runtime.Versioning;
using Gatto.Core.Sandbox;

namespace Gatto.Tests.Sandbox;

//a start whose planted folders would hold gatto's own folder plants nothing, so each refusal leaves no label behind
[SupportedOSPlatform("windows")]
public sealed class SandboxHomeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-sbhome-").FullName;

    public void Dispose() => Links.Remove(_root);

    private string Made(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private SandboxState State(string cwd, string home, params string[] grants) =>
        new(cwd, home, grants, nugetFolder: Made("nuget"), httpCache: Made("http-cache"), tempParent: Made("tmp"));

    private static void Refused(SandboxState state, string line, string unplanted)
    {
        Assert.False(state.TurnOn("--sandbox"));
        Assert.False(state.On);
        Assert.Equal(line, state.DidNotStart);
        Assert.Equal(line, state.Line);
        Assert.False(SandboxGrants.Holds(unplanted));
    }

    [WindowsFact]
    public void A_PROJECT_THAT_HOLDS_THE_HOME_DOES_NOT_START_AND_PLANTS_NOTHING()
    {
        var project = Made("user");
        using var state = State(project, Made("user", ".gatto"));
        Refused(state, $"sandbox did not start: {project} holds gatto's own folder", project);
    }

    [WindowsFact]
    public void THE_HOME_AS_THE_PROJECT_AND_A_FOLDER_INSIDE_IT_DO_NOT_START()
    {
        var home = Made("home");
        using var at = State(home, home);
        Refused(at, $"sandbox did not start: {home} is gatto's own folder", home);
        var inside = Made("home", "sessions");
        using var under = State(inside, home);
        Refused(under, $"sandbox did not start: {inside} is inside gatto's own folder", inside);
    }

    [WindowsFact]
    public void A_REPOSITORY_ROOT_ABOVE_THE_LAUNCH_FOLDER_THAT_HOLDS_THE_HOME_DOES_NOT_START()
    {
        var repo = Made("repo");
        Made("repo", ".git");
        using var state = State(Made("repo", "work"), Made("repo", "home"));
        Refused(state, $"sandbox did not start: {repo} holds gatto's own folder", repo);
    }

    [WindowsFact]
    public void A_GRANT_THAT_HOLDS_THE_HOME_DOES_NOT_START_AND_A_GRANT_INSIDE_THE_HOME_DOES()
    {
        var home = Made("u", "home");
        var above = Made("u");
        using (var refused = State(Made("p"), home, above))
            Refused(refused, $"sandbox did not start: {above} holds gatto's own folder", above);
        using var started = State(Made("p"), home, Made("u", "home", "mailbox"));
        Assert.True(started.TurnOn("--sandbox"), started.Line);
    }

    [WindowsFact]
    public void A_HOME_REACHED_THROUGH_A_JUNCTION_IS_STILL_SEEN()
    {
        var project = Made("p");
        var home = Links.Junction(Path.Combine(_root, "h"), Made("p", "real"));
        using var state = State(project, home);
        Refused(state, $"sandbox did not start: {project} holds gatto's own folder", project);
    }

    [WindowsFact]
    public void A_SHARED_ROOT_THAT_HOLDS_THE_HOME_DOES_NOT_START()
    {
        var nuget = Made("n");
        using var state = new SandboxState(Made("p"), Made("n", "home"), [], nugetFolder: nuget, httpCache: Made("http-cache"), tempParent: Made("tmp"));
        Refused(state, $"sandbox did not start: {nuget} holds gatto's own folder", nuget);
    }
}
