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

    [Theory]
    [InlineData("list")]
    [InlineData("--foo")]
    public void ANY_WORD_EXITS_2_WITH_THE_USAGE_LINE_ON_STDERR(string word)
    {
        var err = new StringWriter();
        var was = Console.Error;
        Console.SetError(err);
        try
        {
            var (exit, output) = Run(true, AtATerminal, rest: word);
            Assert.Equal(2, exit);
            Assert.Equal("", output);
        }
        finally { Console.SetError(was); }
        Assert.Equal("gatto extensions takes no argument", err.ToString().Trim());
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
