using Gatto.Cli;
using Gatto.Cli.Launch;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;

namespace Gatto.Tests;

//the memory and skills budgets are cut from the window the session runs in, which off the local endpoint is the endpoint's and not a model folder's
public sealed class MemoryBudgetWindowTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-budget-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-budget-cwd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    [Theory]
    [InlineData(true, 100_000, 200_000, null)]
    [InlineData(false, 100_000, 200_000, 100_000)]
    [InlineData(false, null, 200_000, 200_000)]
    [InlineData(false, null, null, null)]
    public void the_window_is_the_entrys_then_the_endpoints_off_the_local_endpoint(bool local, int? entry, int? endpoint, int? expected)
        => Assert.Equal(expected, LaunchState.BudgetWindow(null, local, entry, endpoint));

    //40 facts of 250 characters are about 10,000, over the floor's 5,610 and under the ceiling's 13,200
    private LaunchState State(int? endpointContext)
    {
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{}},"default_endpoint":"hosted"}""");
        var memory = Path.Combine(_cwd, ".gatto", "memory");
        Directory.CreateDirectory(memory);
        for (var i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(memory, $"fact-{i:00}.md"), "- " + new string('a', 248) + "\n");
        var config = GattoConfig.Load(_home);
        var endpoints = new Dictionary<string, EndpointConfig>(config.Endpoints, StringComparer.Ordinal)
        {
            ["hosted"] = new("https://hosted.example.test/v1", Context: endpointContext, Models: ["h1"]),
        };
        return new LaunchState(new ParsedArgs("launch", null, null, "", false, false), config, _home, _cwd,
            Path.Combine(_home, "roles"), Path.Combine(_home, "models"), endpoints, null, null, new WarningSink(_ => { }),
            true, [], Gatto.Terminal.GlyphSet.Unicode);
    }

    [Fact]
    public void a_cloud_launch_cuts_the_index_at_the_endpoints_window()
    {
        var res = State(262_144).ResolveRole("default");

        Assert.Equal(0, res.MemoryTruncatedLines);
    }

    [Fact]
    public void a_cloud_launch_with_no_window_anywhere_keeps_the_floor()
    {
        var res = State(null).ResolveRole("default");

        Assert.True(res.MemoryTruncatedLines > 0);
    }

    [Fact]
    public void the_adopted_session_reads_the_same_budget_the_launch_composed_with()
    {
        var state = State(262_144);
        var res = state.ResolveRole("default");
        state.EndpointName = res.EndpointName;
        state.Endpoint = res.Endpoint;
        state.ModelString = res.ModelString;

        Assert.Equal(GattoApp.MemoryBudgetCeiling, state.MemoryBudget(res.Model));
    }
}
