using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Cli;
using Gatto.Core.Loop;
using Gatto.Core.Memory;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//a real launch of an extension that registers a context provider, whose block says what it was handed, read off the wire
[Collection("e2e")]
public sealed partial class ContextBlockLaunchTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-block-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-block-cwd-").FullName;
    private readonly string _notes = Directory.CreateTempSubdirectory("gatto-block-notes-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;
    private readonly TextReader _origIn = Console.In;

    public ContextBlockLaunchTests()
    {
        WriteModel("test-model", 1235);
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", "helper.json"),
            """{"description":"helps with things","tools":["shell"],"turns":3,"append":"You are helper."}""");
        File.WriteAllText(Source, "first text");
        var dir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(dir);
        //each call leaves the session id it was handed in one file and takes its text from another, and a text that opens with boom is thrown
        File.WriteAllText(Path.Combine(dir, "zz_block.csx"), $$"""
            Gatto.Context(r =>
            {
                System.IO.File.AppendAllText(@"{{CallLog}}", r.Session.Id.ToString("D") + "\n");
                var text = System.IO.File.ReadAllText(@"{{Source}}");
                if (text.StartsWith("boom")) throw new InvalidOperationException(text);
                return $"zz block {r.Session.Id:D} {r.Session.Seat} {r.Cwd} {text}";
            });
            """);
        Support.AcceptedHome.AcceptAll(_home);
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Console.SetIn(_origIn);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        foreach (var dir in new[] { _home, _cwd, _notes })
            try { Directory.Delete(dir, true); } catch { }   //the launch holds the compiled extension for the life of the process
    }

    private string Source => Path.Combine(_notes, "source.txt");
    private string CallLog => Path.Combine(_notes, "calls.txt");
    private string[] Calls => File.Exists(CallLog) ? File.ReadAllLines(CallLog) : [];

    private void WriteModel(string id, int port, string extra = "")
    {
        var dir = Path.Combine(_home, "models", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"), $$"""{"files":[{"path":"m.gguf","active":true}],"port":{{port}},"context":8192{{extra}}}""");
    }

    private void WriteConfig(FakeOpenAiServer server, string? role = null) =>
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"local":{"base_url":"{{{server.BaseUrl}}}"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"{{{(role is null ? "" : $",\"default_role\":\"{role}\"")}}}}""");

    private static string Chunk(string deltaJson, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private static FakeResponse Answer(string text) => new(Frames: [Chunk($"{{\"content\":\"{text}\"}}"), Chunk("{}", finish: "stop"), "data: [DONE]\n\n"]);

    //a line of input with what the user does on the disk before typing it
    private sealed class ActingReader((string Line, Action? Before)[] lines) : TextReader
    {
        private int _i;

        public override string? ReadLine()
        {
            if (_i >= lines.Length) return null;
            var (line, before) = lines[_i++];
            before?.Invoke();
            return line;
        }
    }

    private static async Task<(string Out, string Err)> Launch(string[] args, params (string Line, Action? Before)[] typed)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Console.SetIn(new ActingReader(typed));
        Assert.Equal(0, await GattoApp.RunAsync(args));
        return (stdout.ToString(), stderr.ToString());
    }

    private static Task<(string Out, string Err)> OneShot(FakeOpenAiServer server, params string[] args)
    {
        server.Enqueue(Answer("ok"));
        return Launch(["-p", .. args]);
    }

    private static Task<(string Out, string Err)> InTheLoop(FakeOpenAiServer server, int answers, params (string Line, Action? Before)[] typed)
    {
        for (var i = 0; i < answers; i++) server.Enqueue(Answer("ok"));
        return Launch([], [.. typed, ("/quit", null)]);
    }

    //every answer holds the two headings a compaction asks of a summary, so whichever request is the summary's gets one it takes
    private static Task<(string Out, string Err)> Compacting(FakeOpenAiServer server, params (string Line, Action? Before)[] typed)
    {
        for (var i = 0; i < 6; i++) server.Enqueue(Answer("Task / goal: go.\\n\\nImmediate next step: go on."));
        return InTheLoop(server, 0, typed);
    }

    private static string SystemOf(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;

    private static string LastUser(JsonElement body) =>
        body.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;

    //the block's one line, its third word the session id the provider was handed and its fourth the seat
    private static string BlockOf(string text) => Assert.Single(text.Split('\n'), l => l.StartsWith("zz block ", StringComparison.Ordinal));
    private static string IdIn(string block) => block.Split(' ')[2];
    private static string SeatIn(string block) => block.Split(' ')[3];

    [GeneratedRegex(@"This is session (\S+)\.")]
    private static partial Regex Named();
    private static string SessionOf(string system) => Named().Match(system).Groups[1].Value;

    private static int Times(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public async Task THE_ONE_SHOT_LAUNCH_SENDS_THE_BLOCK_BETWEEN_THE_INDEX_AND_THE_SESSION_LINE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        MemoryDir.Write(MemoryDir.FindProjectRoot(_cwd), "planted-fact", "a planted fact 51c0\n");

        await OneShot(server, "hello");

        var system = SystemOf(Assert.Single(server.RequestBodies));
        var block = BlockOf(system);
        Assert.Equal(SessionOf(system), IdIn(block));
        Assert.Equal("gatto/test-model/default", SeatIn(block));
        Assert.EndsWith($" {_cwd} first text", block, StringComparison.Ordinal);
        var at = system.IndexOf(block, StringComparison.Ordinal);
        Assert.InRange(system.IndexOf("a planted fact 51c0", StringComparison.Ordinal), 0, at);
        Assert.InRange(at, 0, system.IndexOf("This is session ", StringComparison.Ordinal));
    }

    //the home holds no policy line, so the composition at the extension commit runs for the provider alone
    [Fact]
    public async Task THE_REPL_LAUNCH_SENDS_THE_BLOCK_WITH_NO_POLICY_LINE_IN_THE_HOME()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await InTheLoop(server, 1, ("hello", null));

        var system = SystemOf(Assert.Single(server.RequestBodies));
        Assert.Equal(SessionOf(system), IdIn(BlockOf(system)));
    }

    [Fact]
    public async Task A_PROVIDER_IS_CALLED_ONCE_AT_A_FRESH_LAUNCH()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await OneShot(server, "hello");

        Assert.Equal([SessionOf(SystemOf(server.RequestBodies[0]))], Calls);
    }

    [Fact]
    public async Task NEW_HANDS_THE_PROVIDER_THE_SESSION_IT_IS_ABOUT_TO_START()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await InTheLoop(server, 2, ("one", null), ("/new", null), ("two", null));

        var systems = server.RequestBodies.Select(SystemOf).ToList();
        Assert.Equal(2, systems.Count);
        Assert.Equal(SessionOf(systems[1]), IdIn(BlockOf(systems[1])));
        Assert.NotEqual(SessionOf(systems[0]), SessionOf(systems[1]));
        Assert.Equal(systems.Select(SessionOf), Calls);
    }

    [Fact]
    public async Task ROLE_HANDS_THE_PROVIDER_THE_NEW_SEAT()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await InTheLoop(server, 2, ("one", null), ("/role helper", null), ("two", null));

        Assert.Equal(["gatto/test-model/default", "gatto/test-model/helper"], server.RequestBodies.Select(b => SeatIn(BlockOf(SystemOf(b)))));
    }

    [Fact]
    public async Task MODEL_ON_A_LISTED_ENDPOINT_HANDS_THE_PROVIDER_THE_INCOMING_MODEL()
    {
        await using var server = new FakeOpenAiServer();
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"hosted":{"base_url":"{{{server.BaseUrl}}}","models":["m-one","m-two"]}},"defaults":{"hosted":{"model":"m-one"}},"default_endpoint":"hosted"}""");

        await InTheLoop(server, 2, ("one", null), ("/model m-two", null), ("two", null));

        Assert.Equal(["gatto/m-one/default", "gatto/m-two/default"], server.RequestBodies.Select(b => SeatIn(BlockOf(SystemOf(b)))));
    }

    //the local road composes in the switch's own decision, against a model folder on the port the session is on
    [Fact]
    public async Task MODEL_ON_THE_LOCAL_ENDPOINT_HANDS_THE_PROVIDER_THE_INCOMING_MODEL()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        var port = new Uri(server.BaseUrl).Port;
        WriteModel("test-model", port, ",\"auto_serve\":false");
        WriteModel("next-model", port, ",\"auto_serve\":false");

        await InTheLoop(server, 2, ("one", null), ("/model next-model", null), ("two", null));

        Assert.Equal(["gatto/test-model/default", "gatto/next-model/default"], server.RequestBodies.Select(b => SeatIn(BlockOf(SystemOf(b)))));
    }

    //the file moves between two turns and the prompt does not, until a compaction composes it again
    [Fact]
    public async Task A_COMPACT_READS_THE_BLOCK_AGAIN()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await Compacting(server, ("one", null), ("two", () => File.WriteAllText(Source, "second text")), ("/compact", null), ("three", null));

        Assert.EndsWith("first text", BlockOf(SystemOf(server.RequestBodies[1])), StringComparison.Ordinal);
        var last = server.RequestBodies[^1];
        Assert.Equal("three", LastUser(last));
        Assert.Contains(Compactor.ContextMarker, SystemOf(last), StringComparison.Ordinal);
        Assert.EndsWith("second text", BlockOf(SystemOf(last)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task THE_BLOCK_IS_BYTE_IDENTICAL_BETWEEN_TWO_REQUESTS_OF_ONE_CONVERSATION()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await InTheLoop(server, 2, ("one", null), ("two", () => File.WriteAllText(Source, "second text")));

        Assert.Equal(2, server.RequestBodies.Count);
        BlockOf(SystemOf(server.RequestBodies[0]));
        Assert.Equal(SystemOf(server.RequestBodies[0]), SystemOf(server.RequestBodies[1]));
        Assert.Single(Calls);
    }

    [Fact]
    public async Task A_SUBAGENT_REQUEST_HOLDS_NO_BLOCK_AND_CALLS_NO_PROVIDER()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        server.Enqueue(new FakeResponse(Frames:
        [
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"t1\",\"function\":{\"name\":\"run_agent\",\"arguments\":\"{\\\"role\\\":\\\"helper\\\",\\\"task\\\":\\\"go\\\"}\"}}]}"),
            Chunk("{}", "tool_calls"), "data: [DONE]\n\n",
        ]));
        server.Enqueue(Answer("done"));
        server.Enqueue(Answer("ok"));

        await Launch(["--yes"], ("use run_agent to check something", null), ("/quit", null));

        Assert.Equal(3, server.RequestBodies.Count);
        BlockOf(SystemOf(server.RequestBodies[0]));
        Assert.Contains("You are helper.", SystemOf(server.RequestBodies[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("zz block", SystemOf(server.RequestBodies[1]), StringComparison.Ordinal);
        BlockOf(SystemOf(server.RequestBodies[2]));
        Assert.Single(Calls);
    }

    [Fact]
    public async Task A_BARE_PREFIX_HOLDS_NO_BLOCK_WHERE_A_LAUNCH_IN_THE_SAME_HOME_HOLDS_ONE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "hello");
        BlockOf(SystemOf(server.RequestBodies[0]));

        var prefix = GattoApp.ComposeSessionPrefix(_home, "local", "test-model");

        Assert.NotNull(prefix);
        Assert.DoesNotContain("zz block", prefix!.SystemText, StringComparison.Ordinal);
        Assert.Single(Calls);
    }

    [Fact]
    public async Task A_THROWING_PROVIDER_IS_ONE_WARNING_ROW_AND_THE_LAUNCH_SURVIVES()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, "boom");

        var (stdout, stderr) = await OneShot(server, "hello");

        Assert.Equal("ok" + Environment.NewLine, stdout);
        Assert.Equal(1, Times(stderr, "! extension: zz_block context: boom" + Environment.NewLine));
        Assert.DoesNotContain("zz block", SystemOf(server.RequestBodies[0]), StringComparison.Ordinal);
    }

    //the launch says the first failure, two more /new with the same one add nothing, and a new message or a failure after a call that returned is said
    [Fact]
    public async Task A_FAILURE_IS_SAID_AGAIN_ONLY_WHEN_ITS_MESSAGE_CHANGES()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, "boom one");

        var (stdout, stderr) = await InTheLoop(server, 0, ("/new", null), ("/new", null),
            ("/new", () => File.WriteAllText(Source, "boom two")),
            ("/new", () => File.WriteAllText(Source, "a text")),
            ("/new", () => File.WriteAllText(Source, "boom two")));

        Assert.Equal(6, Calls.Length);
        Assert.Equal(1, Times(stdout + stderr, "extension: zz_block context: boom one"));
        Assert.Equal(2, Times(stdout + stderr, "extension: zz_block context: boom two"));
    }

    private const string Changed = "Context from extension zz_block changed. The current text replaces the earlier one:\n";

    //the stored prompt goes out byte for byte, the new text rides the first message the user sends, and the resume after it has nothing to say
    [Fact]
    public async Task A_RESUME_AFTER_THE_BLOCK_CHANGED_TELLS_THE_MODEL_AND_THE_USER()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "first");
        File.WriteAllText(Source, "second text");

        var (_, stderr) = await OneShot(server, "second", "--continue");

        Assert.Equal(SystemOf(server.RequestBodies[0]), SystemOf(server.RequestBodies[1]));
        var carried = LastUser(server.RequestBodies[1]);
        Assert.Contains(Changed + BlockOf(carried), carried, StringComparison.Ordinal);
        Assert.EndsWith("second text", BlockOf(carried), StringComparison.Ordinal);
        Assert.EndsWith("\n\nsecond", carried, StringComparison.Ordinal);
        Assert.Contains("told the model what changed: the zz_block context", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_SECOND_RESUME_WITH_NOTHING_CHANGED_SENDS_NO_NOTE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "first");
        File.WriteAllText(Source, "second text");
        await OneShot(server, "second", "--continue");
        Assert.Contains(Changed, LastUser(server.RequestBodies[1]), StringComparison.Ordinal);

        var (_, stderr) = await OneShot(server, "third", "--continue");

        Assert.Equal("third", LastUser(server.RequestBodies[2]));
        Assert.DoesNotContain("told the model", stderr, StringComparison.Ordinal);
    }

    //the text moves between the launches, or the block would equal the stored one and no note would show what the provider was handed
    [Fact]
    public async Task A_RESUME_HANDS_THE_PROVIDER_THE_RESUMED_SESSION()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "first");
        var resumed = SessionOf(SystemOf(server.RequestBodies[0]));
        File.WriteAllText(Source, "second text");

        await OneShot(server, "second", "--continue");

        Assert.Equal(resumed, IdIn(BlockOf(LastUser(server.RequestBodies[1]))));
        Assert.All(Calls, id => Assert.Equal(resumed, id));
    }

    //a replay, then a reset by another role, each one call for the session that goes on
    [Fact]
    public async Task A_RESUME_CALLS_THE_PROVIDER_ONCE_FOR_THE_RESUMED_SESSION()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "first");
        var id = SessionOf(SystemOf(server.RequestBodies[0]));

        await OneShot(server, "second", "--continue");
        Assert.Equal([id, id], Calls);

        WriteConfig(server, role: "helper");
        await OneShot(server, "third", "--continue");
        Assert.Contains("You are helper.", SystemOf(server.RequestBodies[2]), StringComparison.Ordinal);
        Assert.Equal([id, id, id], Calls);
    }

    //nothing is known of a block whose provider failed, so the model is told nothing of it, and a note sent for another change keeps it on record
    [Fact]
    public async Task A_PROVIDER_THAT_THROWS_AT_A_RESUME_SENDS_NO_NOTE_AND_KEEPS_THE_BLOCK_ON_RECORD()
    {
        const string row = "! extension: zz_block context: boom";
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await OneShot(server, "first");
        File.WriteAllText(Source, "boom");

        var (_, alone) = await OneShot(server, "second", "--continue");
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "PLANTED CONTEXT 7c1e\n");
        var (_, beside) = await OneShot(server, "third", "--continue");
        File.WriteAllText(Source, "first text");
        await OneShot(server, "fourth", "--continue");
        File.WriteAllText(Source, "later text");
        await OneShot(server, "fifth", "--continue");

        Assert.Equal("second", LastUser(server.RequestBodies[1]));
        Assert.Equal(1, Times(alone, row));
        Assert.DoesNotContain("told the model", alone, StringComparison.Ordinal);
        Assert.Contains("Context file added: ", LastUser(server.RequestBodies[2]), StringComparison.Ordinal);
        Assert.DoesNotContain("zz_block", LastUser(server.RequestBodies[2]), StringComparison.Ordinal);
        Assert.Equal(1, Times(beside, row));
        Assert.Equal("fourth", LastUser(server.RequestBodies[3]));
        Assert.Contains(Changed, LastUser(server.RequestBodies[4]), StringComparison.Ordinal);
        Assert.All(server.RequestBodies, b => Assert.Equal(SystemOf(server.RequestBodies[0]), SystemOf(b)));
    }

    //the role moves between the launches, so the prompt is composed again and leads with the compaction block the stored one held
    [Fact]
    public async Task A_RESET_RESUME_LEADS_WITH_A_PROMPT_THAT_NAMES_THE_RESUMED_SESSION()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        await Compacting(server, ("one", null), ("/compact", null), ("two", null));
        var stored = SystemOf(server.RequestBodies[^1]);
        Assert.Contains(Compactor.ContextMarker, stored, StringComparison.Ordinal);

        WriteConfig(server, role: "helper");
        await OneShot(server, "three", "--continue");

        var system = SystemOf(server.RequestBodies[^1]);
        Assert.Contains("You are helper.", system, StringComparison.Ordinal);
        Assert.Equal(SessionOf(stored), SessionOf(system));
        Assert.Equal(SessionOf(stored), IdIn(BlockOf(system)));
        Assert.Equal("gatto/test-model/helper", SeatIn(BlockOf(system)));
        Assert.Equal(stored[stored.LastIndexOf(Compactor.ContextMarker, StringComparison.Ordinal)..], system[system.LastIndexOf(Compactor.ContextMarker, StringComparison.Ordinal)..]);
    }

    private static string SummaryIn(string system) => system[system.LastIndexOf(Compactor.ContextMarker, StringComparison.Ordinal)..];

    //the summary is all the model has of what came before, so a switch that composes the prompt again keeps it at the end, one time
    [Theory]
    [InlineData("/role helper", "gatto/test-model/helper")]
    [InlineData("/model next-model", "gatto/next-model/default")]
    public async Task A_SWITCH_AFTER_A_COMPACT_KEEPS_THE_SUMMARY(string line, string seat)
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        var port = new Uri(server.BaseUrl).Port;
        WriteModel("test-model", port, ",\"auto_serve\":false");
        WriteModel("next-model", port, ",\"auto_serve\":false");

        await Compacting(server, ("one", null), ("/compact", null), ("two", null), (line, null), ("three", null), (line, null), ("four", null));

        var held = SystemOf(server.RequestBodies.First(b => LastUser(b) == "two"));
        Assert.Contains("Immediate next step: go on.", SummaryIn(held), StringComparison.Ordinal);
        foreach (var asked in new[] { "three", "four" })
        {
            var system = SystemOf(server.RequestBodies.First(b => LastUser(b) == asked));
            Assert.Equal(seat, SeatIn(BlockOf(system)));
            Assert.Equal(SummaryIn(held), SummaryIn(system));
            Assert.Equal(1, Times(system, Compactor.ContextMarker));
        }
    }

    //the compacted conversation holds no message yet and it is not a new one, so the role switched to does not greet
    [Fact]
    public async Task A_ROLE_SWITCHED_TO_RIGHT_AFTER_A_COMPACT_DOES_NOT_OPEN_THE_CONVERSATION()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Path.Combine(_home, "roles", "greeter.json"),
            """{"description":"greets","tools":["shell"],"turns":3,"append":"You are greeter.","first_message":"good day to you"}""");

        var (stdout, _) = await Compacting(server, ("one", null), ("/compact", null), ("/role greeter", null), ("two", null));

        var last = server.RequestBodies[^1];
        Assert.Contains("You are greeter.", SystemOf(last), StringComparison.Ordinal);
        Assert.Contains("Immediate next step: go on.", SummaryIn(SystemOf(last)), StringComparison.Ordinal);
        Assert.DoesNotContain("good day to you", last.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("good day to you", stdout, StringComparison.Ordinal);
    }

    //a project file that writes about the marker is no summary, wherever it puts it, so a switch does not carry the rest of the old prompt along
    [Theory]
    [InlineData("the block opens with `", "` and a path")]
    [InlineData("an old one\n\n", "old.jsonl)")]
    public async Task A_SWITCH_IN_A_PROJECT_THAT_QUOTES_THE_MARKER_CARRIES_NOTHING(string ahead, string behind)
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), $"{ahead}{Compactor.ContextMarker}{behind}\n\nquoted once 77aa\n");

        var (stdout, _) = await InTheLoop(server, 2, ("one", null), ("/role helper", null), ("two", null), ("/context", null));

        var system = SystemOf(server.RequestBodies[^1]);
        Assert.Contains("You are helper.", system, StringComparison.Ordinal);
        Assert.Equal(1, Times(system, "quoted once 77aa"));
        Assert.Equal(1, Times(system, Compactor.ContextMarker));
        Assert.DoesNotContain(ContextCount.CompactSummary, stdout, StringComparison.Ordinal);
    }

    //the summary and the exchange kept with it can hold the marker too, and all of the block stays, from its own opening on
    [Fact]
    public async Task A_SWITCH_KEEPS_A_SUMMARY_THAT_QUOTES_THE_MARKER_WHOLE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        for (var i = 0; i < 5; i++)
            server.Enqueue(Answer($"Task / goal: go.\\n\\nImmediate next step: go on.\\n\\n{Compactor.ContextMarker}old.jsonl)\\n\\nquoted 88bb"));

        await InTheLoop(server, 0, ("one", null), ("/compact", null), ("two", null), ("/role helper", null), ("three", null));

        static string Block(string system) => system[system.IndexOf(Compactor.ContextMarker, StringComparison.Ordinal)..];
        var held = Block(SystemOf(server.RequestBodies.First(b => LastUser(b) == "two")));
        Assert.Equal(3, Times(held, Compactor.ContextMarker));
        Assert.Equal(held, Block(SystemOf(server.RequestBodies.First(b => LastUser(b) == "three"))));
    }

    //a new conversation starts from nothing, the summary of the one before included
    [Fact]
    public async Task NEW_AFTER_A_COMPACT_DROPS_THE_SUMMARY()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        await Compacting(server, ("one", null), ("/compact", null), ("/new", null), ("/role helper", null), ("two", null));

        Assert.DoesNotContain(Compactor.ContextMarker, SystemOf(server.RequestBodies[^1]), StringComparison.Ordinal);
    }

    //the summary is the conversation that is left, so it has a row at once and keeps it after a request and a switch
    [Fact]
    public async Task CONTEXT_AFTER_A_COMPACT_HAS_A_ROW_FOR_THE_SUMMARY()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        var (stdout, _) = await Compacting(server, ("one", null), ("/context", null), ("/compact", null), ("/context", null), ("two", null), ("/context", null),
            ("/role helper", null), ("/context", null), ("/new", null), ("/context", null));

        var screens = ScreenHead().Split(stdout).Skip(1).ToList();
        Assert.Equal([false, true, true, true, false], screens.Select(s => s.Contains(ContextCount.CompactSummary, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CONTEXT_SHOWS_WHAT_THE_EXTENSION_ADDS_ON_ITS_OWN_ROW()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);

        var (stdout, _) = await InTheLoop(server, 0, ("/context", null));

        Assert.Contains(stdout.Split('\n'), l => l.Contains(" zz_block.csx ", StringComparison.Ordinal));
    }

    //a resume sends the recorded text again, so the row stays though this launch got none from the extension
    [Fact]
    public async Task CONTEXT_ON_A_RESUME_COUNTS_THE_TEXT_THE_MODEL_STILL_HOLDS_THOUGH_THE_EXTENSION_FAILED()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, new string('t', 2_000));
        await OneShot(server, "one");
        File.WriteAllText(Source, "boom");

        for (var i = 0; i < 2; i++) server.Enqueue(Answer("ok"));
        var (stdout, stderr) = await Launch(["--continue"], [("two", null), ("/context", null), ("/quit", null)]);

        Assert.Equal(1, Times(stdout + stderr, "extension: zz_block context: boom"));
        Assert.Contains(new string('t', 2_000), SystemOf(server.RequestBodies[^1]), StringComparison.Ordinal);
        Assert.True(Row(stdout) >= 500, stdout);
    }

    //the total is counted over the text the session sends, so a screen opened before the first message counts the replayed one
    [Fact]
    public async Task CONTEXT_BEFORE_THE_FIRST_MESSAGE_OF_A_REPLAY_COUNTS_THE_TEXT_IT_WILL_SEND()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, new string('t', 2_000));
        await OneShot(server, "one");
        File.WriteAllText(Source, "boom");

        (server.InputTokens, server.TokenizeCount) = (900, t => t.Length / 4);
        await Launch(["--continue"], [("/context", null), ("/quit", null)]);

        Assert.Contains(new string('t', 2_000), server.InputTokensRaw!, StringComparison.Ordinal);
        Assert.Contains("\"one\"", server.InputTokensRaw!, StringComparison.Ordinal);
    }

    //a text that came after the session began rides a user record, and it is still the extension's, so its row holds it
    [Fact]
    public async Task CONTEXT_COUNTS_A_TEXT_THAT_CAME_IN_A_RESUME_NOTE_ON_THE_EXTENSIONS_ROW()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, "short");
        await OneShot(server, "one");
        File.WriteAllText(Source, new string('n', 3_000));

        for (var i = 0; i < 2; i++) server.Enqueue(Answer("ok"));
        var (stdout, _) = await Launch(["--continue"], [("two", null), ("/context", null), ("/quit", null)]);

        Assert.Contains(new string('n', 3_000), LastUser(server.RequestBodies[^1]), StringComparison.Ordinal);
        Assert.True(Row(stdout) >= 750, stdout);
    }

    //the note belongs to the conversation that carried it, so a new one opened after it starts from its own text alone
    [Fact]
    public async Task CONTEXT_AFTER_NEW_COUNTS_NOTHING_OF_THE_SESSION_BEFORE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, "short");
        await OneShot(server, "one");
        File.WriteAllText(Source, new string('n', 3_000));

        for (var i = 0; i < 2; i++) server.Enqueue(Answer("ok"));
        var (stdout, _) = await Launch(["--continue"], [("two", null), ("/new", null), ("/context", null), ("/quit", null)]);

        Assert.InRange(Row(stdout), 750, 1_100);
        Assert.Contains("before the first request", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("resume notes", stdout, StringComparison.Ordinal);
    }

    //on an endpoint that lists its models the one picked again composes the same text, so the note the resume holds for the next message must outlive the pick
    [Fact]
    public async Task THE_SAME_MODEL_PICKED_AGAIN_AFTER_A_RESUME_KEEPS_THE_NOTE_AND_THE_SOURCES()
    {
        await using var server = new FakeOpenAiServer();
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"listed":{"base_url":"{{{server.BaseUrl}}}","models":["test-model"]}},"defaults":{"listed":{"model":"test-model"}},"default_endpoint":"listed"}""");
        File.WriteAllText(Source, new string('t', 2_000));
        await OneShot(server, "one");
        File.WriteAllText(Source, "second text");

        for (var i = 0; i < 2; i++) server.Enqueue(Answer("ok"));
        var (stdout, stderr) = await Launch(["--continue"], [("/model test-model", null), ("/context", null), ("two", null), ("/quit", null)]);

        Assert.Contains(new string('t', 2_000), SystemOf(server.RequestBodies[^1]), StringComparison.Ordinal);
        Assert.True(Row(stdout) >= 500, stdout);
        Assert.True(LastUser(server.RequestBodies[^1]).StartsWith(Gatto.Core.Session.ResumeUpdate.FirstLine, StringComparison.Ordinal), stdout + stderr);
    }

    //the count /context printed on the extension's row, past the mark of an estimate, which differs between the two glyph sets
    private static int Row(string stdout) =>
        int.Parse(RowTokens().Match(Assert.Single(stdout.Split('\n'), l => l.Contains(" zz_block.csx ", StringComparison.Ordinal))).Groups[1].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);

    //the turns a resume loaded ride the next request, so the screen counts them before the first message, beside what a compaction left
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CONTEXT_BEFORE_THE_FIRST_MESSAGE_OF_A_RESUME_COUNTS_THE_LOADED_TURNS(bool compacted)
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        (string, Action?)[] compact = compacted ? [("one", null), ("/compact", null)] : [];
        await Compacting(server, [.. compact, (new string('w', 3_000), null)]);

        var (stdout, _) = await Launch(["--continue"], [("/context", null), ("/quit", null)]);

        Assert.Contains("before the first request", stdout, StringComparison.Ordinal);
        Assert.InRange(CountOn("user", stdout), 740, 1_000);
        Assert.Equal(compacted, stdout.Contains(ContextCount.CompactSummary, StringComparison.Ordinal));
    }

    //the note a resume holds for the first message is as sure to be sent as the turns are, so it is counted while it waits
    [Fact]
    public async Task CONTEXT_COUNTS_A_RESUME_NOTE_THAT_WAITS_FOR_THE_FIRST_MESSAGE()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(Source, "short");
        await OneShot(server, "one");
        File.WriteAllText(Source, new string('n', 3_000));

        var (stdout, _) = await Launch(["--continue"], [("/context", null), ("/quit", null)]);
        (server.InputTokens, server.TokenizeCount) = (900, t => t.Length / 4);
        await Launch(["--continue"], [("/context", null), ("/quit", null)]);

        Assert.Contains("before the first request", stdout, StringComparison.Ordinal);
        Assert.Contains("resume notes", stdout, StringComparison.Ordinal);
        Assert.True(Row(stdout) >= 750, stdout);
        using var counted = JsonDocument.Parse(server.InputTokensRaw!);
        Assert.Contains(new string('n', 3_000), LastUser(counted.RootElement), StringComparison.Ordinal);
    }

    //what the last session's requests went out without stays cut in the next one, so the screen does not count it whole
    [Fact]
    public async Task CONTEXT_ON_A_RESUME_COUNTS_A_RESULT_AS_THE_LAST_SESSION_CUT_IT()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        var seed = new Gatto.Core.Session.Conversation("sys");
        seed.AddUser("read it");
        seed.AddAssistant("", [new Gatto.Core.Client.ToolCall("c1", "read_file", "{}")]);
        seed.AddToolResult("c1", new Gatto.Core.Tools.ToolResult(new string('t', 12_000)));
        seed.AddAssistant("done", shape: new Gatto.Core.Client.ShapeMark(4, 1.0));
        new Gatto.Core.Session.SessionStore(_home, _cwd).Save(seed);

        var (stdout, _) = await Launch(["--continue"], [("/context", null), ("/quit", null)]);

        Assert.InRange(CountOn(@"tool results \S 1", stdout), 10, 600);
    }

    private string ProjectNotes => Path.Combine(_cwd, "GATTO.md");

    private const string FilesRow = @"context files \S 1";

    //a resume sends the recorded prompt again, so the row measures the file as the session read it, whatever became of it since
    [Theory]
    [InlineData("short")]
    [InlineData(null)]
    public async Task CONTEXT_ON_A_RESUME_COUNTS_THE_CONTEXT_FILE_THE_MODEL_STILL_HOLDS(string? now)
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(ProjectNotes, new string('g', 3_000));
        await OneShot(server, "one");
        if (now is null) File.Delete(ProjectNotes); else File.WriteAllText(ProjectNotes, now);

        var (before, _) = await Launch(["--continue"], [("/context", null), ("/quit", null)]);
        for (var i = 0; i < 2; i++) server.Enqueue(Answer("ok"));
        var (after, _) = await Launch(["--continue"], [("two", null), ("/context", null), ("/quit", null)]);

        Assert.Contains(new string('g', 3_000), SystemOf(server.RequestBodies[^1]), StringComparison.Ordinal);
        Assert.InRange(CountOn(FilesRow, before), 750, 1_000);
        Assert.InRange(CountOn(FilesRow, after), 750, 1_000);
    }

    //the summary sits behind the parts, so it moves none of them
    [Fact]
    public async Task CONTEXT_ON_A_RESUME_AFTER_A_COMPACT_COUNTS_THE_CONTEXT_FILE_THE_MODEL_STILL_HOLDS()
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(ProjectNotes, new string('g', 3_000));
        await Compacting(server, ("one", null), ("/compact", null), ("two", null));
        File.WriteAllText(ProjectNotes, "short");

        var (stdout, _) = await Launch(["--continue"], [("/context", null), ("/quit", null)]);

        Assert.InRange(CountOn(FilesRow, stdout), 750, 1_000);
        Assert.Contains(ContextCount.CompactSummary, stdout, StringComparison.Ordinal);
    }

    //both compose the prompt again from the files as they are now, so the row follows them
    [Theory]
    [InlineData("/new")]
    [InlineData("/compact")]
    public async Task CONTEXT_AFTER_A_RECOMPOSE_IN_A_RESUMED_SESSION_COUNTS_THE_FILE_AS_IT_IS_NOW(string line)
    {
        await using var server = new FakeOpenAiServer();
        WriteConfig(server);
        File.WriteAllText(ProjectNotes, new string('g', 3_000));
        await Compacting(server, ("one", null));
        File.WriteAllText(ProjectNotes, "short");

        //grown while the session is open, so neither the recorded prompt nor the one this launch composed has its size
        var (stdout, _) = await Launch(["--continue"], [(line, () => File.WriteAllText(ProjectNotes, new string('n', 6_000))), ("/context", null), ("/quit", null)]);

        Assert.InRange(CountOn(FilesRow, stdout), 1_500, 1_750);
    }

    //the pick composes the same text as this launch did, which is not the one the session holds
    [Fact]
    public async Task THE_SAME_MODEL_PICKED_AGAIN_AFTER_A_RESUME_KEEPS_THE_ROWS_OF_THE_SESSION()
    {
        await using var server = new FakeOpenAiServer();
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"listed":{"base_url":"{{{server.BaseUrl}}}","models":["test-model"]}},"defaults":{"listed":{"model":"test-model"}},"default_endpoint":"listed"}""");
        File.WriteAllText(ProjectNotes, new string('g', 3_000));
        await OneShot(server, "one");
        File.WriteAllText(ProjectNotes, "short");

        var (stdout, _) = await Launch(["--continue"], [("/model test-model", null), ("/context", null), ("/quit", null)]);

        Assert.InRange(CountOn(FilesRow, stdout), 750, 1_000);
    }

    //the count on the row with this label, past its swatch and the mark of an estimate, which differ between the two glyph sets. the share beside it is drawn only where the window is known
    private static int CountOn(string label, string stdout)
    {
        var row = Regex.Match(stdout, $@"\S {label}\s+\D?([\d,]+)(\s+[\d.]+%|\r?$)", RegexOptions.Multiline);
        Assert.True(row.Success, stdout);
        return int.Parse(row.Groups[1].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);
    }

    //the opening of one /context screen, its dot left open since the two glyph sets differ in it
    [GeneratedRegex(@"context \S [\d,]+ of ")]
    private static partial Regex ScreenHead();

    [GeneratedRegex(@"zz_block\.csx\s+\D?([\d,]+)")]
    private static partial Regex RowTokens();
}
