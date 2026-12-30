using Gatto.Cli;
using Gatto.Cli.Launch;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Session;
using Gatto.Extensions;
using Gatto.Roles;

namespace Gatto.Tests.Cli;

//the line that sends a question on gatto to its guide: which seats get it, and that no recompose drops it
public sealed class GuideLineTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-guideline-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-guideline-cwd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    private string Roles => Path.Combine(_home, "roles");
    private string Line => RoleComposition.GuideLine(Path.Combine(GattoHome.Spelled(_home), "guide", "write-an-extension.md"));

    private readonly List<string> _warned = [];

    private LaunchState State(string seat = "{}", string? guide = null)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{}},"default_endpoint":"hosted"}""");
        ShippedExtensions.EnsureWritten(_home);
        File.WriteAllText(Path.Combine(Roles, "seat.json"), seat);
        if (guide is not null) File.WriteAllText(Path.Combine(Roles, "guide.json"), guide);
        var config = GattoConfig.Load(_home);
        var endpoints = new Dictionary<string, EndpointConfig>(config.Endpoints, StringComparer.Ordinal) { ["hosted"] = new("https://hosted.example.test/v1", Models: ["h1"]) };
        var store = new SessionStore(_home, _cwd);
        var state = new LaunchState(new ParsedArgs("launch", null, null, "", false, false), config, _home, _cwd, Roles, Path.Combine(_home, "models"),
            endpoints, null, "h1", new WarningSink(_warned.Add), false, [], Gatto.Terminal.GlyphSet.Unicode, sessionOf: () => store.Identity.IdText);
        var files = state.ReadRoleFiles();
        var res = state.ResolveRole("seat", files.Files);
        (state.Role, state.Model, state.Endpoint, state.EndpointName, state.ModelString) = (res.Role, res.Model, res.Endpoint, res.EndpointName, res.ModelString);
        state.Commit(res.Comp, res.Skills);
        state.HoldRoleFiles(files);
        return state;
    }

    private static int Times(string text, string part) => text.Split(part).Length - 1;

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"tools":["read_file","run_agent"]}""")]
    public void A_SEAT_THAT_CAN_FOLLOW_IT_GETS_THE_LINE_ONCE_AND_KEEPS_IT(string seat)
    {
        var state = State(seat);

        Assert.Equal(1, Times(state.Comp.SystemText, Line));
        Assert.Equal(1, Times(state.RecomposeSystem().Text, Line));
        Assert.True(state.Comp.SystemText.IndexOf(Line, StringComparison.Ordinal) > state.Comp.SystemText.IndexOf("Working directory:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"raw":true}""")]
    [InlineData("""{"tools":["read_file"]}""")]
    [InlineData("""{"tools":["run_agent"]}""")]
    [InlineData("""{"tools":[]}""")]
    public void A_SEAT_THAT_CANNOT_FOLLOW_IT_AND_A_RAW_ONE_GET_NONE(string seat)
    {
        var state = State(seat);

        Assert.DoesNotContain("role guide", state.Comp.SystemText, StringComparison.Ordinal);
        Assert.DoesNotContain("role guide", state.RecomposeSystem().Text, StringComparison.Ordinal);
    }

    //a role the user wrote under this name may be about anything, so the line stands only for the one that reads the manual
    [Theory]
    [InlineData("""{"append":"you guide the user through the museum"}""", false)]
    [InlineData("""{"append":"read ~\\.gatto\\guide\\index.md","callable":false}""", false)]
    [InlineData("""{"append":"mine, but read ~\\.gatto\\guide\\index.md first"}""", true)]
    [InlineData("""{"append":"read ~/.gatto/guide/index.md"}""", true)]
    public void THE_LINE_STANDS_WHILE_THE_GUIDE_READS_THE_MANUAL(string guide, bool stands) =>
        Assert.Equal(stands, State(guide: guide).Comp.SystemText.Contains(Line, StringComparison.Ordinal));

    [Fact]
    public void WITHOUT_A_GUIDE_THERE_IS_NO_LINE()
    {
        var state = State();
        File.Delete(Path.Combine(Roles, "guide.json"));

        Assert.DoesNotContain("role guide", state.ResolveRole("seat", state.ReadRoleFiles().Files).Comp.SystemText, StringComparison.Ordinal);
    }

    //the list rides every request, so a switch that is refused changes nothing in it and says nothing about a file it read on the way
    [Fact]
    public void A_REFUSED_ROLE_SWITCH_KEEPS_THE_ROLES_IT_HAD()
    {
        var state = State();
        var held = state.RoleFiles;
        File.Delete(Path.Combine(Roles, "guide.json"));
        File.WriteAllText(Path.Combine(Roles, "broken.json"), "{oops");

        Assert.False(state.SwitchRole("nobody").Success);

        Assert.Same(held, state.RoleFiles);
        Assert.Empty(_warned);
        Assert.Contains(Line, state.RecomposeSystem().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_CHILD_NEVER_GETS_THE_LINE()
    {
        var state = State();

        foreach (var role in state.RoleFiles.Append(RoleFile.Default).Append(RoleFile.Default with { Model = "h1" }))
            Assert.DoesNotContain("role guide", state.ComposeChild(role).Comp.SystemText, StringComparison.Ordinal);
    }

    //the prefix is a cost on every request, so two launches of one home send the same bytes there
    [Fact]
    public void THE_LINE_IS_THE_SAME_AT_EVERY_LAUNCH()
    {
        string LineOf() => State().GuideFor(RoleFile.Default, State().RoleFiles)!;
        Assert.Equal(LineOf(), LineOf());
        Assert.Equal(Line, LineOf());
    }
}
