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
        JsonDocument.Parse(File.ReadAllText(config)).RootElement.TryGetProperty("extensions_off", out var l)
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
        Assert.Equal(["usage: gatto extensions list", "       gatto extensions repo [list | add <address> | remove <address>]"],
            err.TrimEnd().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LIST_UNDER_EITHER_FACT_EXITS_2_WITH_THE_REFUSAL(bool session, bool stdin)
    {
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extension_repos":["someone/tools"]}""");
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
        Assert.Contains("extensions from someone/tools run inside gatto, with its access to this PC", output);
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
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extension_repos":["someone/tools"]}""");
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
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extension_repos":"someone/tools"}""");
        var (exit, _, err) = Words(AtATerminal, NoFetch, "repo", "list");
        Assert.Equal(2, exit);
        Assert.Contains("\"extension_repos\" with the wrong type", err);
    }

    [Fact]
    public void THE_ROWS_OF_A_HOME_WHOSE_SCRIPT_NEVER_RETURNS_PRINT_WITHOUT_RUNNING_IT()
    {
        PlantHang();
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
        WriteConfig("""{"endpoints":{},"default_endpoint":"local","extensions_off":["hang"]}""");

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
}
