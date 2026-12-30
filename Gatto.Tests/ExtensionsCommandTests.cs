using System.Text.Json;
using Gatto.Cli;
using Gatto.Core;
using Gatto.Terminal;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//gatto extensions on a home of its own: the words it takes, the rows it prints, the panel it opens, and the toggle under the refusal
[Collection("e2e")]
public sealed class ExtensionsCommandTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-ext-cmd-").FullName;
    private string Config => Path.Combine(_home, "gatto.json");
    private string Marker => Path.Combine(_home, "ran.txt");

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private static readonly TerminalFacts AtATerminal = new(SessionVariable: false, StdinRedirected: false);
    private static ConsoleKeyInfo Space => new(' ', ConsoleKey.Spacebar, false, false, false);
    private static ConsoleKeyInfo Esc => new('\u001b', ConsoleKey.Escape, false, false, false);

    private sealed class Keys(params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public bool KeyAvailable => false;
        public ConsoleKeyInfo ReadKey() => _q.Count > 0 ? _q.Dequeue() : throw new InvalidOperationException("scripted too few keys");
    }

    //a script that would write the marker and never return, so a command that ran it fails both ways
    private void PlantHang()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, "extensions")).FullName;
        var marker = Marker.Replace("\\", "\\\\");
        File.WriteAllText(Path.Combine(dir, "hang.csx"), $"System.IO.File.WriteAllText(\"{marker}\", \"ran\");\nwhile (true) {{ }}\n");
    }

    private void WriteConfig(string json) => File.WriteAllText(Config, json);

    private static IEnumerable<string?> Off(string config) =>
        JsonDocument.Parse(File.ReadAllText(config)).RootElement.TryGetProperty("extensions", out var x) && x.TryGetProperty("off", out var l)
            ? l.EnumerateArray().Select(e => e.GetString()) : [];

    private (int Exit, string Out) Run(bool interactive, TerminalFacts facts, ITermSurface? screen = null, IKeySource? keys = null, params string[] rest)
    {
        var output = new StringWriter();
        var ctx = new CommandContext(output, _home, interactive, null, Screen: screen, Keys: keys, Terminal: facts);
        var exit = ExtensionsCommand.RunAsync(new ParsedArgs("extensions", null, null, null, false, false, Rest: rest), ctx).GetAwaiter().GetResult();
        return (exit, output.ToString());
    }

    //the words on a home of their own and a fetch that never leaves the test, with what reached stdout and stderr
    private (int Exit, string Out, string Err) Words(TerminalFacts facts, Gatto.Core.Repos.Fetch? fetch, params string[] rest)
    {
        var output = new StringWriter();
        var err = new StringWriter();
        var was = Console.Error;
        Console.SetError(err);
        try
        {
            var ctx = new CommandContext(output, _home, false, null, Terminal: facts, Fetch: fetch);
            var exit = ExtensionsCommand.RunAsync(new ParsedArgs("extensions", null, null, null, false, false, Rest: rest), ctx).GetAwaiter().GetResult();
            return (exit, output.ToString(), err.ToString());
        }
        finally { Console.SetError(was); }
    }

    private static readonly Gatto.Core.Repos.Fetch NoFetch = (_, _, _) => throw new InvalidOperationException("no request belongs to this case");

    private static Gatto.Core.Repos.Fetch Serving(string json) =>
        (_, _, _) => Task.FromResult(Gatto.Core.Repos.FetchOutcome.Of(System.Text.Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("--foo")]
    [InlineData("wobble")]
    [InlineData("list", "extra")]
    [InlineData("repo")]
    [InlineData("repo", "add")]
    [InlineData("repo", "list", "extra")]
    public void A_FORM_THIS_GATTO_LACKS_EXITS_2_WITH_THE_USAGE_ON_STDERR(params string[] rest)
    {
        var (exit, output, err) = Words(AtATerminal, NoFetch, rest);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Equal(["usage: gatto extensions [list | add <name> | update <name> | remove <name>]", "       gatto extensions repo [list | add <address> | remove <address>]"],
            err.TrimEnd().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LIST_UNDER_EITHER_FACT_EXITS_2_WITH_THE_REFUSAL(bool session, bool stdin)
    {
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extensions":{"repos":["someone/tools"]}}""");
        var (exit, output, err) = Words(new TerminalFacts(session, stdin), NoFetch, "list");
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Equal("gatto extensions list runs only at a terminal", err.Trim());
    }

    [Fact]
    public void REPO_ADD_AT_A_TERMINAL_WRITES_THE_KEY_AND_EXITS_0()
    {
        var (exit, output, _) = Words(AtATerminal, Serving("""{"format":1,"extensions":[]}"""), "repo", "add", "someone/tools");
        Assert.Equal(0, exit);
        Assert.Contains("added someone/tools, offers nothing", output);
        Assert.Contains("extensions run inside gatto and share the same access to your system", output);
        Assert.Contains("someone/tools", File.ReadAllText(Config));
    }

    [Fact]
    public void A_REPOSITORY_THAT_DID_NOT_ANSWER_EXITS_1()
    {
        var (exit, output, _) = Words(AtATerminal, (_, _, _) => Task.FromResult(new Gatto.Core.Repos.FetchOutcome(Gatto.Core.Repos.FetchKind.NoAnswer)),
            "repo", "add", "someone/tools");
        Assert.Equal(1, exit);
        Assert.Contains("someone/tools did not answer", output);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public void REPO_LIST_RUNS_UNDER_EITHER_FACT()
    {
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extensions":{"repos":["someone/tools"]}}""");
        var (exit, output, _) = Words(new TerminalFacts(true, true), NoFetch, "repo", "list");
        Assert.Equal(0, exit);
        Assert.Contains("someone/tools", output);
    }

    [Fact]
    public void A_RECORD_THAT_DOES_NOT_READ_IS_SAID_UNDER_THE_ROWS()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "cards.csx"), "var a = 1;\n");
        File.WriteAllText(Path.Combine(dir, ".installed.json"), "not json");

        var (exit, output) = Run(false, AtATerminal);

        Assert.Equal(0, exit);
        Assert.Equal(".installed.json was not read", output.TrimEnd().Split('\n')[^1].Trim());
    }
    [Fact]
    public void A_BROKEN_KEY_IS_A_CONFIG_ERROR_ON_STDERR()
    {
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extensions":{"repos":"someone/tools"}}""");
        var (exit, _, err) = Words(AtATerminal, NoFetch, "repo", "list");
        Assert.Equal(2, exit);
        Assert.Contains("\"extensions.repos\" with the wrong type", err);
    }

    [Fact]
    public void THE_ROWS_OF_A_HOME_WHOSE_SCRIPT_NEVER_RETURNS_PRINT_WITHOUT_RUNNING_IT()
    {
        PlantHang();
        Support.AcceptedHome.AcceptAll(_home);
        WriteConfig("""{"endpoints":{},"default_endpoint":"local"}""");

        var (exit, output) = Run(false, AtATerminal);

        Assert.Equal(0, exit);
        Assert.Contains("hang  on", output);
        Assert.False(File.Exists(Marker));
    }

    //the way out of a home an extension hangs: the panel turns it off in gatto.json and the next launch never compiles it
    [Fact]
    public void SPACE_IN_THE_PANEL_TURNS_THE_HANGING_SCRIPT_OFF_IN_GATTO_JSON()
    {
        PlantHang();
        WriteConfig("""{"endpoints":{},"default_endpoint":"local"}""");
        var screen = new SyncSurface();

        var (exit, _) = Run(true, AtATerminal, screen, new Keys(Space, Esc));

        Assert.Equal(0, exit);
        Assert.Equal(["hang"], Off(Config));
        Assert.Contains("off", TermText.StripAnsiForWidth(screen.Text));
        Assert.False(File.Exists(Marker));
    }

    //an escape leaves the header alone on screen: the panel moves up over every row it painted and erases below
    [Fact]
    public void ESC_ERASES_THE_PANEL()
    {
        PlantHang();
        WriteConfig("""{"endpoints":{},"default_endpoint":"local"}""");
        var screen = new SyncSurface();

        Run(true, AtATerminal, screen, new Keys(Esc));

        var rows = screen.Text.Split('\n').Length - 1;
        Assert.EndsWith(Ansi.Up(rows) + "\r" + Ansi.ClearBelow + Ansi.ShowCursor, screen.Text);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void THE_TOGGLE_UNDER_EITHER_FACT_SAYS_THE_REFUSAL_AND_CHANGES_NOTHING(bool sessionVariable, bool stdinRedirected)
    {
        PlantHang();
        WriteConfig("""{"endpoints":{},"default_endpoint":"local"}""");
        var before = File.ReadAllBytes(Config);
        var screen = new SyncSurface();

        var (exit, _) = Run(true, new TerminalFacts(sessionVariable, stdinRedirected), screen, new Keys(Space, Esc));

        Assert.Equal(0, exit);
        Assert.Contains(ExtensionToggle.Refusal, screen.Text);
        Assert.Equal(before, File.ReadAllBytes(Config));
    }

    //a redirected stdout at a console is a person piping the list, so the rows print plain and nothing is refused
    [Fact]
    public void A_PIPE_AT_A_CONSOLE_PRINTS_THE_PLAIN_ROWS_WITH_NO_INK()
    {
        PlantHang();
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extensions":{"off":["hang"]}}""");

        var (exit, output) = Run(false, AtATerminal);

        Assert.Equal(0, exit);
        Assert.DoesNotContain('\u001b', output);
        Assert.Contains("hang  off", output);
        Assert.DoesNotContain(ExtensionToggle.Refusal, output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_FRESH_HOME_WITH_NO_GATTO_JSON_SAYS_NO_EXTENSIONS_AND_WRITES_NO_FILE(bool interactive)
    {
        var (exit, output) = Run(interactive, AtATerminal, new SyncSurface(), new Keys());

        Assert.Equal(0, exit);
        Assert.Contains("no extensions in the home", output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_home));
    }

    [Fact]
    public void A_TOGGLE_IN_A_HOME_WITH_NO_GATTO_JSON_SCAFFOLDS_IT_AND_RECORDS_THE_NAME()
    {
        PlantHang();

        var (exit, _) = Run(true, AtATerminal, new SyncSurface(), new Keys(Space, Esc));

        Assert.Equal(0, exit);
        Assert.Equal(["hang"], Off(Config));
    }

    [Fact]
    public void A_BROKEN_GATTO_JSON_IS_A_CONFIG_ERROR()
    {
        PlantHang();
        WriteConfig("{ not json");

        Assert.Throws<GattoConfigException>(() => Run(false, AtATerminal));
    }

    private static ConsoleKeyInfo Down => new('\0', ConsoleKey.DownArrow, false, false, false);
    private static ConsoleKeyInfo Enter => new('\r', ConsoleKey.Enter, false, false, false);

    //every file of the home by its bytes, so a refused form is shown to have written nothing
    private Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(_home, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(_home, f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    private readonly SyncSurface _screen = new();
    private readonly StringWriter _stdout = new();

    //keys that look at stdout when the first one is read, so a test sees what was printed before the question
    private sealed class Looking(Func<string> look, params ConsoleKeyInfo[] keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public string? AtFirstKey { get; private set; }
        public bool KeyAvailable => false;
        public ConsoleKeyInfo ReadKey() { AtFirstKey ??= look(); return _q.Dequeue(); }
    }

    //a list asked before any row still opens under the header, as the question of a worded remove does
    [Fact]
    public void THE_HEADER_IS_PRINTED_BEFORE_A_NO_NAME_LIST_OPENS()
    {
        PlantQuill();
        var keys = new Looking(() => _stdout.ToString(), Esc);

        var (exit, _, _) = AtAConsole(AtATerminal, keys, NoFetch, "remove");

        Assert.Equal(0, exit);
        Assert.Contains("gatto extensions", keys.AtFirstKey);
    }

    //the add list removes nothing, so its footer is the one the rich face shows
    [Fact]
    public void THE_ADD_LIST_SAYS_ESC_TO_CANCEL_AND_NOTHING_ABOUT_REMOVING()
    {
        PlantQuill();
        var index = "{\"format\":1,\"extensions\":[{\"name\":\"ink\",\"sha256\":\"" + new string('a', 64)
            + "\",\"api\":10,\"description\":\"d\",\"licence\":\"MIT\"}]}";

        var (exit, _, _) = AtAConsole(AtATerminal, new Keys(Esc), Serving(index), "add");

        Assert.Equal(0, exit);
        var screen = TermText.StripAnsiForWidth(_screen.Text);
        Assert.Contains("someone/tools/ink", screen);
        Assert.Contains("Esc to cancel", screen);
        Assert.DoesNotContain("removed", screen);
    }

    //quill installed from someone/tools with its settings beside it, the repository added
    private void PlantQuill()
    {
        WriteConfig("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local","extensions":{"repos":["someone/tools"]}}""");
        var dir = Directory.CreateDirectory(Path.Combine(_home, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "quill.csx"), "//quill\n");
        File.WriteAllText(Path.Combine(dir, "quill.json"), "{}");
        Gatto.Core.Repos.InstalledRecord.Write(_home, r => r["quill"] = new("someone/tools", new string('a', 64)));
    }

    //the words at a console whose keys are scripted and whose fetch is the test's
    private (int Exit, string Out, string Err) AtAConsole(TerminalFacts facts, IKeySource keys, Gatto.Core.Repos.Fetch fetch, params string[] rest)
    {
        var output = _stdout;
        var err = new StringWriter();
        var was = Console.Error;
        Console.SetError(err);
        try
        {
            var ctx = new CommandContext(output, _home, true, null, Screen: _screen, Keys: keys, Terminal: facts, Fetch: fetch);
            var exit = ExtensionsCommand.RunAsync(new ParsedArgs("extensions", null, null, null, false, false, Rest: rest), ctx).GetAwaiter().GetResult();
            return (exit, output.ToString(), err.ToString());
        }
        finally { Console.SetError(was); }
    }

    public static TheoryData<bool, bool, string> RefusedForms()
    {
        var data = new TheoryData<bool, bool, string>();
        foreach (var (session, stdin) in new[] { (true, false), (false, true) })
            foreach (var form in new[] { "list", "repo add a/b", "repo remove someone/tools", "add quill", "update quill", "remove quill", "add", "update", "remove" })
                data.Add(session, stdin, form);
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusedForms))]
    public void UNDER_EITHER_FACT_EVERY_FORM_THAT_ACTS_IS_REFUSED_WITH_NO_REQUEST_NO_LIST_AND_THE_HOME_BYTE_EQUAL(bool session, bool stdin, string form)
    {
        PlantQuill();
        var before = Snapshot();

        var words = form.Split(' ');
        var (exit, output, err) = AtAConsole(new TerminalFacts(session, stdin), new Keys(), NoFetch, words);

        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Equal("gatto extensions " + string.Join(' ', words.Take(words[0] == "repo" ? 2 : 1)) + " runs only at a terminal", err.TrimEnd());
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UNDER_EITHER_FACT_THE_BARE_FORM_AND_REPO_LIST_STILL_RUN(bool session, bool stdin)
    {
        PlantQuill();
        var before = Snapshot();

        Assert.Equal(0, AtAConsole(new TerminalFacts(session, stdin), new Keys(), NoFetch, "repo", "list").Exit);
        Assert.Equal(0, Run(false, new TerminalFacts(session, stdin)).Exit);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void A_REMOVE_WITH_NO_CONSOLE_TO_ASK_ON_EXITS_2_ON_STDERR_AND_DELETES_NOTHING()
    {
        PlantQuill();
        var before = Snapshot();

        var (exit, output, err) = Words(AtATerminal, NoFetch, "remove", "quill");

        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Equal("gatto extensions remove asks first, which needs a terminal", err.TrimEnd());
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void A_REMOVE_AT_A_CONSOLE_ASKS_KEEP_FIRST_AND_REMOVE_TAKES_THE_SCRIPT_ITS_SETTINGS_AND_ITS_RECORD()
    {
        PlantQuill();

        var (exit, output, _) = AtAConsole(AtATerminal, new Keys(Down, Enter), NoFetch, "remove", "quill");

        Assert.Equal(0, exit);
        Assert.Contains("removed quill", output);
        Assert.False(File.Exists(Path.Combine(_home, "extensions", "quill.csx")));
        Assert.False(File.Exists(Path.Combine(_home, "extensions", "quill.json")));
        Assert.Null(Gatto.Core.Repos.InstalledRecord.Read(_home).Of("quill"));
    }

    [Fact]
    public void ENTER_ON_THE_REMOVE_QUESTION_KEEPS_AND_EXITS_0()
    {
        PlantQuill();
        var before = Snapshot();

        var (exit, output, _) = AtAConsole(AtATerminal, new Keys(Enter), NoFetch, "remove", "quill");

        Assert.Equal(0, exit);
        Assert.Contains("nothing was removed", output);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void ADD_OF_A_NAME_GATTO_SHIPS_WRITES_IT_BACK_WITH_NO_REQUEST()
    {
        WriteConfig("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local"}""");

        var (exit, output, _) = Words(AtATerminal, NoFetch, "add", "web_search");

        Assert.Equal(0, exit);
        Assert.Contains("installed web_search, on at the next launch", output);
        Assert.Equal(Gatto.Extensions.ShippedExtensions.Extension("web_search"), File.ReadAllText(Path.Combine(_home, "extensions", "web_search.csx")));
    }

    [Fact]
    public void THE_ROLES_NAMING_AN_ENDPOINT_SKIP_A_BROKEN_UNRELATED_ROLE_FILE()
    {
        var roles = Directory.CreateDirectory(Path.Combine(_home, "roles")).FullName;
        File.WriteAllText(Path.Combine(roles, "reader.json"), """{"endpoint":"far"}""");
        File.WriteAllText(Path.Combine(roles, "default.json"), """{"endpoint":"far"}""");
        File.WriteAllText(Path.Combine(roles, "coder.json"), """{"endpoint":"local"}""");
        File.WriteAllText(Path.Combine(roles, "broken.json"), "{ not json");

        Assert.Equal(["default.json", "reader.json"], ExtensionsCommand.RolesNaming(roles, "far"));
    }
}
