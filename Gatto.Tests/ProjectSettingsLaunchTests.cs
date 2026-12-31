using System.Text.Json;
using Gatto.Cli;
using Gatto.Core.Loop.Permissions;
using Gatto.Tests.Fakes;
using Gatto.Tests.Support;

namespace Gatto.Tests;

//the real launch with a project's settings file in its folder, on the plain face a redirected console takes
[Collection("e2e")]
public sealed class ProjectSettingsLaunchTests : IDisposable
{
    private const string Marker = "PROJECT-NOTES-5C1D";

    private readonly string _root = Directory.CreateTempSubdirectory("gatto-project-launch-").FullName;
    private readonly string _home;
    private readonly string _parent;
    private readonly string _cwd;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;
    private readonly TextReader _origIn = Console.In;

    public ProjectSettingsLaunchTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _parent = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        _cwd = Directory.CreateDirectory(Path.Combine(_parent, "app")).FullName;
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        var modelDir = Directory.CreateDirectory(Path.Combine(_home, "models", "test-model")).FullName;
        File.WriteAllText(Path.Combine(modelDir, "profile.json"), "{\"files\":[{\"path\":\"m.gguf\",\"active\":true}],\"port\":1235,\"context\":8192,\"auto_serve\":false}");
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Console.SetIn(_origIn);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Chunk(string deltaJson, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private sealed record Run(int Exit, string Out, string Err, IReadOnlyList<JsonElement> Requests)
    {
        public string System => Requests[^1].GetProperty("messages")[0].GetProperty("content").GetString()!;
        public IEnumerable<string?> Tools => Requests[^1].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString());
    }

    //a tool call the model makes before its plain answers, null in a test that needs none
    private string? _firstReply;

    private async Task<Run> Launch(string stdin = "hello\n/quit\n", string homeExtra = "", params string[] args)
    {
        await using var server = new FakeOpenAiServer();
        if (_firstReply is { } first) server.Enqueue(new FakeResponse(Frames: [Chunk(first), Chunk("{}", finish: "tool_calls"), "data: [DONE]\n\n"]));
        for (var i = 0; i < 3; i++) server.Enqueue(new FakeResponse(Frames: [Chunk("{\"content\":\"ok\"}"), Chunk("{}", finish: "stop"), "data: [DONE]\n\n"]));
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"local":{"base_url":"{{{server.BaseUrl}}}"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"{{{homeExtra}}}}""");
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Console.SetIn(new StringReader(stdin));
        var exit = await GattoApp.RunAsync(args);
        return new(exit, stdout.ToString(), stderr.ToString(), server.RequestBodies);
    }

    [Fact]
    public async Task A_PROJECT_FILE_IS_READ_IN_THE_LAUNCH_FOLDER_AND_NOT_IN_A_PARENT()
    {
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), Marker);
        ProjectFile.Set(_parent, """{"context_files":{"compat":true}}""");
        Assert.DoesNotContain(Marker, (await Launch()).System, StringComparison.Ordinal);

        ProjectFile.Set(_cwd, """{"context_files":{"compat":true}}""");
        Assert.Contains(Marker, (await Launch()).System, StringComparison.Ordinal);
    }

    //the file of older builds sits where it is and says nothing to this one, so a home that says wild is wild
    [Fact]
    public async Task AN_OLD_DOT_GATTO_JSON_IS_READ_BY_NOTHING()
    {
        File.WriteAllText(Path.Combine(_cwd, ".gatto.json"), """{"wild":false,"no_such_key":1}""");

        var run = await Launch("/wild never\n/quit\n", ",\"wild\":true");

        Assert.Equal(0, run.Exit);
        Assert.Contains("wild mode off for this session, gatto.json sets \"wild\": true", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(".gatto.json", run.Out + run.Err, StringComparison.Ordinal);
    }

    //a key can hold what a terminal acts on, and the file may be a stranger's
    [Fact]
    public async Task A_REFUSAL_PRINTS_NO_ESCAPE_FROM_THE_FILE()
    {
        ProjectFile.Set(_cwd, """{"\u001b]0;taken\u0007key":1}""");

        var run = await Launch();

        Assert.Equal(2, run.Exit);
        Assert.StartsWith($"unknown key in {ProjectFile.Shown} settings: ", run.Err, StringComparison.Ordinal);
        Assert.Contains("key", run.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Err, c => char.IsControl(c) && c is not ('\r' or '\n'));
        Assert.Empty(run.Requests);
    }

    [WindowsFact]
    public async Task A_PROJECT_FILE_THAT_CANNOT_BE_READ_STARTS_THE_SESSION_AND_SAYS_ITS_LINE()
    {
        var path = ProjectFile.Set(_cwd, """{"context_files":{"compat":true}}""");
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), Marker);
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var run = await Launch(args: ["-p", "hello"]);

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain(Marker, run.System, StringComparison.Ordinal);
        Assert.Single(run.Err.Split('\n'), l => l.TrimEnd() ==
            $"! {ProjectFile.Shown} could not be read (The process cannot access the file because it is being used by another process), its settings are not used");
        Assert.DoesNotContain("could not be read", run.Out, StringComparison.Ordinal);
    }

    //the memory tools are what a project can take from a session and the bare prefix must keep, since it prices the home alone
    [Fact]
    public async Task A_BARE_PREFIX_READS_NO_PROJECT_FILE()
    {
        ProjectFile.Set(_cwd, """{"memory":{"enabled":false}}""");
        var run = await Launch();
        Assert.DoesNotContain("memory_write", run.Tools);

        var prefix = GattoApp.ComposeSessionPrefix(_home, "local", "test-model");

        Assert.Contains(prefix!.Tools, t => t.Name == "memory_write");
    }

    [Theory]
    [InlineData("false", "0.6", "60%")]
    [InlineData("0.9", "0.6", "60%")]
    [InlineData("0.9", "false", null)]
    public async Task THE_PROJECT_NUMBER_FOR_AUTO_COMPACT_IS_THE_THRESHOLD_IN_FORCE(string home, string project, string? shown)
    {
        ProjectFile.Set(_cwd, $$"""{"auto_compact":{{project}}}""");

        var run = await Launch("hello\n/context\n/quit\n", $",\"auto_compact\":{home}");

        if (shown is null) Assert.DoesNotContain("auto-compacts at", run.Out, StringComparison.Ordinal);
        else Assert.Contains($"auto-compacts at {shown}", run.Out, StringComparison.Ordinal);
    }

    //the set is asked for by name on both sides, so the host the test runs on decides nothing
    [Theory]
    [InlineData("ascii", "unicode", true)]
    [InlineData("unicode", "ascii", false)]
    public async Task A_PROJECT_GLYPH_SETTING_IS_THE_SET_THE_LAUNCH_HOLDS_AFTER_ITS_READ(string home, string project, bool dots)
    {
        PermissionStore.Load(_home, _cwd, out _).SetWild(true, persist: true);
        ProjectFile.Set(_cwd, $$"""{"glyphs":"{{project}}"}""");

        var run = await Launch("/quit\n", $",\"glyphs\":\"{home}\"");

        var notice = Assert.Single(run.Out.Split('\n'), l => l.Contains("wild mode: ON", StringComparison.Ordinal));
        Assert.Equal(dots, notice.Any(c => c > 127));
    }

    //a subagent's rows are painted from marks made after the launch, and they come from the set in force
    [Theory]
    [InlineData("ascii", "unicode", "·")]
    [InlineData("unicode", "ascii", ".")]
    public async Task A_PROJECT_GLYPH_SETTING_REACHES_THE_ROWS_OF_A_SUBAGENT(string home, string project, string dot)
    {
        File.WriteAllText(Path.Combine(_home, "roles", "looker.json"), """{"description":"looks","tools":["read_file"]}""");
        ProjectFile.Set(_cwd, $$"""{"glyphs":"{{project}}"}""");
        _firstReply = JsonSerializer.Serialize(new
        {
            tool_calls = new[] { new { index = 0, id = "c1", type = "function", function = new { name = "run_agent", arguments = """{"role":"looker","task":"look"}""" } } },
        });

        var run = await Launch(homeExtra: $",\"glyphs\":\"{home}\"");

        Assert.Contains($"[agent] looker {dot} turn 1", run.Out, StringComparison.Ordinal);
    }

    //every composition inside a session takes the values of its launch, so an edit of the file moves no prefix
    [Fact]
    public async Task AN_EDIT_IN_THE_MIDDLE_OF_A_SESSION_WAITS_FOR_THE_NEXT_LAUNCH()
    {
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), Marker);
        await using var server = new FakeOpenAiServer();
        for (var i = 0; i < 3; i++) server.Enqueue(new FakeResponse(Frames: [Chunk("{\"content\":\"ok\"}"), Chunk("{}", finish: "stop"), "data: [DONE]\n\n"]));
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"local":{"base_url":"{{{server.BaseUrl}}}"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"}""");
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
        Console.SetOut(new StringWriter());
        Console.SetIn(new EditingInput(["hi", "/new", "again", "/quit"], "/new", () => ProjectFile.Set(_cwd, """{"context_files":{"compat":true}}""")));

        Assert.Equal(0, await GattoApp.RunAsync([]));

        Assert.Equal(2, server.RequestCount);
        Assert.DoesNotContain(Marker, server.RequestBodies[1].GetProperty("messages")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Contains(Marker, (await Launch()).System, StringComparison.Ordinal);
    }

    //the edit runs just before its line reaches the reader, the one moment a scripted session can change a file between turns
    private sealed class EditingInput(string[] lines, string before, Action edit) : TextReader
    {
        private int _i;

        public override string? ReadLine()
        {
            if (_i >= lines.Length) return null;
            if (lines[_i] == before) edit();
            return lines[_i++];
        }
    }
}
