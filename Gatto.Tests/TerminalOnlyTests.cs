using System.Text.Json;
using Gatto.Cli;
using Gatto.Core.Repos;
using Gatto.Core.Tools;

namespace Gatto.Tests;

//the one predicate under every fetch, arm and delete of the extensions commands, fed its two facts through a seam and never the real process
public sealed class TerminalOnlyTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-terminal-only-").FullName;

    public TerminalOnlyTests() =>
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{},"default_endpoint":"local","extensions":{"off":["a"]}}""");

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void EITHER_FACT_REFUSES(bool sessionVariable, bool stdinRedirected, bool refuses) =>
        Assert.Equal(refuses, TerminalOnly.Refuses(sessionVariable, stdinRedirected));

    //the refusal's limit: a process started outside the shell call's environment and pipe sees neither fact, so the act runs
    [Fact]
    public void WITH_BOTH_FACTS_REMOVED_AS_A_PROCESS_STARTED_OUTSIDE_THE_SHELL_CALL_HAS_THEM_THE_ACT_RUNS()
    {
        var armed = new ArmedSources();
        Assert.Null(ExtensionToggle.Set(armed, _home, "c", on: false, new TerminalFacts(SessionVariable: false, StdinRedirected: false)));
        Assert.False(armed.IsOn("c"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_TOGGLE_UNDER_EITHER_FACT_CHANGES_NEITHER_THE_FLAG_NOR_THE_FILE(bool sessionVariable, bool stdinRedirected)
    {
        var armed = new ArmedSources(["a"]);
        var before = File.ReadAllBytes(Path.Combine(_home, "gatto.json"));

        var line = ExtensionToggle.Set(armed, _home, "a", on: true, new TerminalFacts(sessionVariable, stdinRedirected));

        Assert.Equal("turning a source on or off runs only at a terminal", line);
        Assert.False(armed.IsOn("a"));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_home, "gatto.json")));
        Assert.Equal(["a"], JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement
            .GetProperty("extensions").GetProperty("off").EnumerateArray().Select(e => e.GetString()));
    }
}
