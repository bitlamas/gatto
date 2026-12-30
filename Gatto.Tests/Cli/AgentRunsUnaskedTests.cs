using System.Text.Json;
using Gatto.Cli;
using Gatto.Cli.Launch;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Loop.Permissions;
using Gatto.Roles;
using Gatto.Roles.Agents;

namespace Gatto.Tests.Cli;

//which run_agent calls the session's gate passes with nobody asked, through the launch state that answers it
public sealed class AgentRunsUnaskedTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-unasked-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-unasked-cwd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    private sealed class Denies : IPermissionPrompter
    {
        public int Asked { get; private set; }
        public PermissionDecision AskWithReason(PermissionRequest request) { Asked++; return new(PermissionAnswer.Deny); }
    }

    private const string Reads = "\"tools\":[\"read_file\",\"glob\",\"grep\"]";

    //a session on the hosted endpoint with its model h1, and the roles a test needs
    private LaunchState State(string seat = "{}", params (string Name, string Json)[] roles)
    {
        var dir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{}},"default_endpoint":"hosted"}""");
        File.WriteAllText(Path.Combine(dir, "seat.json"), seat);
        foreach (var (name, json) in roles) File.WriteAllText(Path.Combine(dir, name + ".json"), json);
        var config = GattoConfig.Load(_home);
        var endpoints = new Dictionary<string, EndpointConfig>(config.Endpoints, StringComparer.Ordinal)
        {
            ["hosted"] = new("https://hosted.example.test/v1", Models: ["h1", "h2"]),
            ["second"] = new("https://second.example.test/v1", Models: ["s1"]),
        };
        var state = new LaunchState(new ParsedArgs("launch", null, null, "", false, false), config, _home, _cwd, dir, Path.Combine(_home, "models"),
            endpoints, null, null, new WarningSink(_ => { }), false, [], Gatto.Terminal.GlyphSet.Unicode)
        {
            EndpointName = "hosted", Endpoint = endpoints["hosted"], ModelString = "h1", Role = RoleFile.Load(dir, "seat"),
        };
        state.HoldRoleFiles(state.ReadRoleFiles());
        return state;
    }

    private static string Call(string role) => JsonSerializer.Serialize(new { role, task = "look" });

    //null when the gate passed the call with nobody asked, else what it threw
    private Exception? Gate(LaunchState state, string args, out int asked)
    {
        var prompter = new Denies();
        var gate = new PermissionGate(PermissionStore.Load(_home, _cwd, out _), prompter, autoYes: false, agentRunsUnasked: state.RunsUnasked);
        var thrown = Record.Exception(() => gate.CheckAsync(new HookPayload(Call: new ToolCall("c1", "run_agent", args))).GetAwaiter().GetResult());
        asked = prompter.Asked;
        return thrown;
    }

    private void Passes(LaunchState state, string args)
    {
        Assert.Null(Gate(state, args, out var asked));
        Assert.Equal(0, asked);
    }

    private void Asks(LaunchState state, string args)
    {
        Assert.NotNull(Gate(state, args, out var asked));
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData("{" + Reads + "}")]
    [InlineData("{\"tools\":[\"grep\"]}")]
    [InlineData("{\"tools\":[\"read_file\",\"web_search\",\"run_agent\"]}")]   //a name no child can hold gives it nothing
    [InlineData("{\"model\":\"h1\"," + Reads + "}")]
    [InlineData("{\"endpoint\":\"hosted\"," + Reads + "}")]
    public void A_CALL_TO_A_ROLE_THAT_ONLY_READS_PASSES_UNASKED(string role) => Passes(State(roles: ("looker", role)), Call("looker"));

    [Fact]
    public void A_CALL_TO_A_ROLE_WITH_NO_TOOLS_LIST_ASKS() => Asks(State(roles: ("maker", "{}")), Call("maker"));

    [Theory]
    [InlineData("shell")]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    public void A_CALL_TO_A_ROLE_THAT_HOLDS_A_TOOL_THAT_CHANGES_THINGS_ASKS(string tool) =>
        Asks(State(roles: ("maker", "{\"tools\":[\"read_file\",\"" + tool + "\"]}")), Call("maker"));

    [Fact]
    public void A_CALL_TO_A_ROLE_ON_ANOTHER_ENDPOINT_ASKS() =>
        Asks(State(roles: ("away", "{\"endpoint\":\"second\"," + Reads + "}")), Call("away"));

    [Fact]
    public void A_CALL_TO_A_ROLE_ON_ANOTHER_MODEL_ASKS() =>
        Asks(State(roles: ("other", "{\"model\":\"h2\"," + Reads + "}")), Call("other"));

    [Fact]
    public void A_DEFAULT_CHILD_ASKS_AND_PASSES_WHEN_THE_SEAT_ONLY_READS()
    {
        Asks(State(), Call("default"));
        Passes(State("{\"tools\":[\"read_file\",\"run_agent\"]}"), Call("default"));
    }

    [Fact]
    public void A_CHILD_WITH_NO_TOOL_PASSES() => Passes(State(roles: ("mute", "{\"tools\":[]}")), Call("mute"));

    [Fact]
    public void A_ROLE_SWITCH_CHANGES_WHAT_A_DEFAULT_CHILD_MAY_DO_UNASKED()
    {
        var state = State(roles: ("looker", "{" + Reads + "}"));
        Asks(state, Call("default"));

        state.Role = state.RoleFiles.Single(r => r.Name == "looker");
        Passes(state, Call("default"));

        state.Role = RoleFile.Default;
        Asks(state, Call("default"));
    }

    [Fact]
    public void ARGUMENTS_THAT_DO_NOT_PARSE_ARE_REFUSED_AND_NOT_ASKED()
    {
        Assert.IsType<CannotApplyException>(Gate(State(), "{bad", out var asked));
        Assert.Equal(0, asked);
    }

    //nobody is asked about a child that never starts, and the tool's own words name what was wrong
    [Theory]
    [InlineData("""{"role":"Looker","task":"x"}""", "no role named 'Looker'")]
    [InlineData("""{"role":"nobody","task":"x"}""", "no role named 'nobody'")]
    [InlineData("""{"role":"main","task":"x"}""", "role 'main' cannot be called by run_agent")]
    [InlineData("""{"role":"looker"}""", "missing required parameter: task")]
    [InlineData("""{"task":"x"}""", "missing required parameter: role")]
    [InlineData("[]", "missing required parameter: role")]
    [InlineData("", "missing required parameter: role")]
    public void A_CALL_THAT_STARTS_NO_CHILD_IS_ANSWERED_BY_THE_TOOL(string args, string says)
    {
        var state = State(roles: [("looker", "{" + Reads + "}"), ("main", "{\"callable\":false}")]);
        Passes(state, args);
        using var doc = JsonDocument.Parse(args.Length > 0 ? args : "{}");
        Assert.StartsWith(says, Assert.ThrowsAny<Exception>(() => RunAgentTool.Asked(doc.RootElement, state.RoleFiles)).Message, StringComparison.Ordinal);
    }

    //a name given twice is one name to both, so the gate never passes one role while another runs
    [Theory]
    [InlineData("looker", "default")]
    [InlineData("default", "looker")]
    public void THE_ROLE_THE_GATE_JUDGES_IS_THE_ROLE_THAT_RUNS(string first, string second)
    {
        var state = State(roles: ("looker", "{" + Reads + "}"));
        var args = "{\"role\":\"" + first + "\",\"role\":\"" + second + "\",\"task\":\"x\"}";
        using var doc = JsonDocument.Parse(args);

        var runs = RunAgentTool.Asked(doc.RootElement, state.RoleFiles).Role;

        Assert.Equal(runs.Name == "looker", state.RunsUnasked(new ToolCall("c1", "run_agent", args)));
    }

    //a gate built without the answer asks for every call, so a caller that forgets it opens nothing
    [Fact]
    public void A_GATE_THAT_CANNOT_TELL_ASKS()
    {
        var prompter = new Denies();
        var gate = new PermissionGate(PermissionStore.Load(_home, _cwd, out _), prompter, autoYes: false);
        Assert.ThrowsAny<Exception>(() => gate.CheckAsync(new HookPayload(Call: new ToolCall("c1", "run_agent", Call("looker")))).GetAwaiter().GetResult());
        Assert.Equal(1, prompter.Asked);
    }
}
