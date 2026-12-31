using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Commands;
using Gatto.Core.Home;
using Gatto.Core.Tools;
using Gatto.Repl.Prompts;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//the /help and /extensions panels through the rich face: two tabs, Enter compose, the toggle and what it leaves behind, the same panel while a turn runs
[Collection("e2e")]
public sealed class HelpPanelReplTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-help-panel-").FullName;
    private readonly string _cwd;

    public HelpPanelReplTests()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        _cwd = Directory.CreateDirectory(Path.Combine(_home, "project")).FullName;
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{},"default_endpoint":"local","extensions":{"off":["late"]}}""");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_home, recursive: true); }
        catch (Exception) { }   //a test that failed mid-run may still hold the folder for a moment
    }

    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo EnterKey = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);
    private static readonly ConsoleKeyInfo Right = new('\0', ConsoleKey.RightArrow, false, false, false);
    private static readonly ConsoleKeyInfo Space = new(' ', ConsoleKey.Spacebar, false, false, false);
    private static readonly ConsoleKeyInfo Backspace = new('\b', ConsoleKey.Backspace, false, false, false);

    //a home of four sources in discovery order: cards loaded with a command, late off at launch, lumo serving the endpoint, web_search loaded with two tools
    private sealed class Home
    {
        private readonly string _path;
        public readonly ArmedSources Armed = new(["late"]);
        public readonly ToolRegistry Tools;
        public readonly CommandRegistry Commands;
        public readonly List<(string Name, bool On)> Sets = [];
        public Gatto.Cli.TerminalFacts Facts = new(SessionVariable: false, StdinRedirected: false);

        public Home(string path)
        {
            _path = path;
            Tools = new ToolRegistry(Armed);
            Tools.Register(new StubTool("read_file"));
            Tools.Register(new StubTool("web_search"), extension: true, origin: "web_search");
            Tools.Register(new StubTool("web_fetch"), extension: true, origin: "web_search");
            Commands = new CommandRegistry(Armed);
            Commands.Add(CommandRow.OfText("/card", "", "draw a card", (_, _) => Task.FromResult("a card"), "cards.csx", "cards"));
        }

        //a source a test plants while the panel is open, as a file dropped into the folder would read
        public volatile string? Planted;

        public IReadOnlyList<ExtensionView> Views() =>
        [
            new("cards", Armed.IsOn("cards"), true, false, null, false, [], ["/card"], [], RemovedHere: Armed.IsRemoved("cards")),
            new("late", Armed.IsOn("late"), false, true, null, false, [], [], []),
            new("lumo", Armed.IsOn("lumo"), true, false, null, true, [], [], ["lumo"]),
            new("web_search", Armed.IsOn("web_search"), true, false, null, false, ["web_search", "web_fetch"], [], []),
            .. Planted is { } p ? [new ExtensionView(p, true, false, false, null, false, [], [], [])] : Array.Empty<ExtensionView>(),
        ];

        public string? Set(string name, bool on)
        {
            Sets.Add((name, on));
            return Gatto.Cli.ExtensionToggle.Set(Armed, _path, name, on, Facts);
        }
    }

    private RichReplHarness Harness(Home home) =>
        new(_cwd, tools: home.Tools, commands: home.Commands,
            listTools: () => [.. home.Tools.Specs().Select(s => new ToolInfo(s.Name, s.Description, null))],
            listExtensions: home.Views, setExtension: home.Set);

    //the panel holds the tallest height it drew, so a narrowed search and a shorter tab pad to it and its top never moves
    [Fact]
    public async Task A_SEARCH_AND_A_SHORTER_TAB_KEEP_THE_PANELS_HEIGHT()
    {
        var home = new Home(_home);
        var chrome = new Gatto.Repl.Render.Chrome.ChromeHandle();
        var h = new RichReplHarness(_cwd, width: 120, height: 20, chrome: chrome, tools: home.Tools, commands: home.Commands,
            listTools: () => [.. home.Tools.Specs().Select(s => new ToolInfo(s.Name, s.Description, null))],
            listExtensions: home.Views, setExtension: home.Set);
        var run = h.RunAsync(60_000);
        int PromptRows() => chrome.Painter!.ComposeChromeBlock(120, 20).Rows.Count(r => r.Region == Gatto.Repl.Render.ChromeRegion.Prompt);

        h.Keys.Line("/help");
        await Shows(h, s => s.Contains("Enter compose"), "the panel never opened");
        var list = PromptRows();
        foreach (var c in "?mod") await Press(h, new ConsoleKeyInfo(c, ConsoleKey.None, false, false, false));
        await Shows(h, s => s.Contains("Esc back") && s.Contains("/model"), "the search never narrowed the list");
        var searched = PromptRows();
        await Press(h, Esc);
        await Press(h, Esc);
        await Press(h, Right);
        await Shows(h, s => s.Contains("wild mode on or off"), "the shortcuts tab never showed");
        var tab = PromptRows();

        Assert.Equal(list, searched);
        Assert.Equal(list, tab);
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    private string[]? OffInFile()
    {
        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        return root.TryGetProperty("extensions", out var x) && x.TryGetProperty("off", out var off) ? [.. off.EnumerateArray().Select(e => e.GetString()!)] : null;
    }

    //a panel reads its last key without sampling, as every modal does, so the test samples once that key has left and the composer gets the next
    private static async Task Release(RichReplHarness h)
    {
        await h.UntilAsync(() => h.Keys.Pending == 0, Waits.Bound);
        await Task.Delay(100);
        _ = h.Keys.KeyAvailable;
    }

    private static async Task Press(RichReplHarness h, ConsoleKeyInfo key)
    {
        _ = h.Keys.KeyAvailable;
        h.Keys.Key(key);
        await h.UntilAsync(() => h.Keys.Pending == 0, Waits.Bound);
    }

    private static async Task Shows(RichReplHarness h, Func<string, bool> holds, string what) =>
        Assert.True(await h.UntilAsync(() => holds(h.ScreenText()), Waits.Bound), $"{what}:\n{h.ScreenText()}");

    private static async Task ToExtensions(RichReplHarness h)
    {
        h.Keys.Line("/extensions");
        await Shows(h, s => s.Contains("web_search") && s.Contains("lumo"), "the extensions panel never showed its rows");
    }

    [Fact]
    public async Task HELP_AT_REST_SHOWS_TWO_TABS_AND_EXTENSIONS_ITS_OWN_PANEL()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        h.Keys.Line("/help");
        await Shows(h, s => s.Contains("help    commands    shortcuts") && !s.Contains("shortcuts    extensions") && s.Contains("this screen") && s.Contains("↓ 7 more"),
            "the commands tab never listed the built-ins and the registered row under the tabbed title");
        await Shows(h, s => s.Contains("↑↓ move   Enter compose   ←→ tabs   Esc close"), "the commands tab's key row");
        await Press(h, Right);
        await Shows(h, s => s.Contains(Gatto.Terminal.WildKeys.KeyName) && s.Contains("wild mode on or off") && s.Contains("←→ tabs   Esc close")
            && !s.Contains("Enter compose"), "the shortcuts tab never showed its rows and its two keys");
        await Press(h, Esc);
        await Release(h);
        await Shows(h, s => !s.Contains("Enter compose") && !s.Contains("wild mode on or off"), "the panel never closed");
        await ToExtensions(h);
        await Shows(h, s => s.Contains("tools web_search, web_fetch") && s.Contains("command /card"), "the extensions panel never named what each source holds");
        await Shows(h, s => s.Contains("Space on or off"), "the extensions panel's key row never named Space on a loaded source");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task ENTER_ON_A_COMMAND_PUTS_ITS_TEXT_IN_THE_COMPOSER_AND_RUNS_NOTHING()
    {
        var h = Harness(new Home(_home));
        var run = h.RunAsync(60_000);

        h.Keys.Line("/help");
        await Shows(h, s => s.Contains("Enter compose"), "the panel never opened");
        for (var i = 0; i < 4; i++) await Press(h, Down);
        await Press(h, EnterKey);
        await Release(h);
        h.Keys.Key(new ConsoleKeyInfo('z', ConsoleKey.Z, false, false, false));
        await Shows(h, s => s.Contains("/model z"), "the composer never held the command with its space");
        Assert.Empty(h.Client.Requests);
        for (var i = 0; i < 8; i++) h.Keys.Key(Backspace);
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task SPACE_TURNS_A_LOADED_SOURCE_OFF_AND_ON_AT_ONCE_AND_THE_FILE_FOLLOWS()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        for (var i = 0; i < 3; i++) await Press(h, Down);
        await Press(h, Space);
        await Shows(h, s => s.Contains("off  tools web_search, web_fetch"), "the row never said off before its names");
        Assert.DoesNotContain("web_search", home.Tools.Specs().Select(t => t.Name));
        Assert.Equal(["late", "web_search"], OffInFile());

        await Press(h, Space);
        await Shows(h, s => !s.Contains("off  tools web_search"), "the row never came back on");
        Assert.Contains("web_search", home.Tools.Specs().Select(t => t.Name));
        Assert.Equal(["late"], OffInFile());
        await Press(h, Esc);
        await Release(h);
        //a fresh session's first request reads everything anyway, so no line is owed
        Assert.DoesNotContain("reads the whole conversation again", h.ScreenText(), StringComparison.Ordinal);
        h.Keys.Line("/quit");
        await run;
    }

    //until the server reports a count the footer counts the definitions itself, so a source turned off leaves it as the panel closes
    [Fact]
    public async Task A_SOURCE_TURNED_OFF_LEAVES_THE_FOOTER_S_COUNT_AS_THE_PANEL_CLOSES()
    {
        var home = new Home(_home);
        home.Tools.Register(new FooterContextTests.WordyTool(), extension: true, origin: "web_search");
        var h = new RichReplHarness(_cwd, tools: home.Tools, commands: home.Commands, contextBudget: 10_000,
            listTools: () => [.. home.Tools.Specs().Select(s => new ToolInfo(s.Name, s.Description, null))],
            listExtensions: home.Views, setExtension: home.Set);
        var run = h.RunAsync(60_000);

        await Shows(h, s => s.Contains("ctx 2"), "the footer never counted the wordy tool");
        await ToExtensions(h);
        for (var i = 0; i < 3; i++) await Press(h, Down);
        await Press(h, Space);
        await Shows(h, s => s.Contains("off  tools web_search"), "the row never said off");
        await Press(h, Esc);
        await Shows(h, s => s.Contains("ctx 0%"), "the footer kept the definitions of a source that is off");
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task A_SOURCE_REMOVED_BY_ITS_WORDS_LEAVES_THE_FOOTER_S_COUNT_TOO()
    {
        var home = new Home(_home);
        home.Tools.Register(new FooterContextTests.WordyTool(), extension: true, origin: "web_search");
        var ok = new Gatto.Core.Repos.RepoResult(Gatto.Core.Repos.RepoOutcome.Done, [Gatto.Core.Repos.RepoLine.Of("it is gone")]);
        var words = new Gatto.Repl.Commands.ExtensionCommands(_ => Task.FromResult(ok), () => ok, (_, _) => Task.FromResult(ok), _ => ok, () => null)
        {
            PlanRemove = (name, _) => { home.Armed.Remove(name); return (null, ok); }
        };
        var h = new RichReplHarness(_cwd, tools: home.Tools, commands: home.Commands, contextBudget: 10_000, extensionCommands: words);
        var run = h.RunAsync(60_000);

        await Shows(h, s => s.Contains("ctx 2"), "the footer never counted the wordy tool");
        h.Keys.Line("/extensions remove web_search");
        await Shows(h, s => s.Contains("it is gone"), "the remove never answered");
        await Shows(h, s => s.Contains("ctx 0%"), "the footer kept the definitions of a source that was removed");
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task A_SOURCE_OFF_AT_LAUNCH_TURNED_ON_WAITS_FOR_THE_NEXT_LAUNCH_AND_THE_ENDPOINT_S_FILE_NAMES_NO_SPACE()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Press(h, Down);
        await Shows(h, s => s.Contains("late") && s.Contains("Space on or off"), "the off row never named Space");
        await Press(h, Space);
        await Shows(h, s => s.Contains("on at the next launch"), "the row off at launch never said it waits for the next launch");
        Assert.False(home.Views()[1].Loaded);

        await Press(h, Down);
        await Shows(h, s => s.Contains("serves this session's endpoint") && !s.Contains("Space on or off"),
            "the endpoint's file still named Space or never said what it serves");
        await Press(h, Space);
        Assert.Equal([("late", true)], home.Sets);
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //off moves the tool list, so a talked session owes the reread line at the close, and a call written against the old list answers unknown tool
    [Fact]
    public async Task AN_OFF_IN_A_TALKED_SESSION_SAYS_THE_REREAD_LINE_AND_A_LATER_CALL_ANSWERS_UNKNOWN_TOOL()
    {
        var home = new Home(_home);
        var h = Harness(home);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("first answer"), new StreamEvent.Finished("stop", null));
        h.Client.EnqueueTurn(new StreamEvent.ToolCallReady(new ToolCall("c1", "web_search", "{}")), new StreamEvent.Finished("tool_calls", null));
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("done"), new StreamEvent.Finished("stop", null));
        var run = h.RunAsync(60_000);

        h.Keys.Line("hello");
        await Shows(h, s => s.Contains("first answer"), "the first turn never answered");
        await ToExtensions(h);
        for (var i = 0; i < 3; i++) await Press(h, Down);
        await Press(h, Space);
        await Shows(h, s => s.Contains("off  tools web_search"), "the row never turned off");
        await Press(h, Esc);
        await Release(h);
        await Shows(h, s => s.Contains("the next request reads the whole conversation again"), "the close never said the reread line");

        h.Keys.Line("search");
        await Shows(h, s => s.Contains("done"), "the turn with the call never ended");
        Assert.Contains(h.Convo.Messages, m => m.Role == "tool" && m.Content == "unknown tool: web_search");
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task A_WRITE_THAT_FAILS_LEAVES_THE_ROW_TOGGLED_WITH_ITS_LINE_UNDER_IT_AND_THE_PANEL_UP()
    {
        var home = new Home(_home);
        Directory.CreateDirectory(Path.Combine(_home, "gatto.json.tmp"));
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Press(h, Space);
        await Shows(h, s => s.Contains("off  command /card") && s.Contains("could not write") && s.Contains("Space on or off"),
            "the row never turned off with the write's line under it");
        Assert.False(home.Armed.IsOn("cards"));
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //an off command leaves the commands tab when the user goes back to it, rather than being typed and refused
    [Fact]
    public async Task AFTER_AN_OFF_THE_COMMANDS_TAB_NO_LONGER_LISTS_THE_SOURCE_S_COMMAND()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Press(h, Space);
        await Shows(h, s => s.Contains("off  command /card"), "cards never turned off");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/help");
        await Shows(h, s => s.Contains("Enter compose") && !s.Contains("cards.csx") && !s.Contains("draw a card"), "the commands tab still listed /card");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //read-only while a turn runs: Space is neither named nor taken, and the row names it again once the turn ends under the open panel
    [Fact]
    public async Task MID_TURN_SPACE_IS_NOT_NAMED_OR_TAKEN_AND_COMES_BACK_WHEN_THE_TURN_ENDS()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var held = new TaskCompletionSource();
        h.Client.HoldNextTurn = ct => held.Task.WaitAsync(ct);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("the answer"), new StreamEvent.Finished("stop", null));
        var run = h.RunAsync(60_000);

        h.Keys.Line("go");
        Assert.True(await h.UntilAsync(() => h.Client.Requests.Count == 1, Waits.Bound), "the turn never started");
        await ToExtensions(h);
        await Shows(h, s => s.Contains("↑↓ move   Esc close") && !s.Contains("Space on or off"), "the mid-turn row named Space");
        await Press(h, Space);
        Assert.Empty(home.Sets);

        held.SetResult();
        await Shows(h, s => s.Contains("Space on or off"), "the row never named Space once the turn ended under the panel");
        await Press(h, Space);
        Assert.True(await h.UntilAsync(() => home.Sets.Count == 1, Waits.Bound), "Space never acted once named");
        await Press(h, Esc);
        await Release(h);
        await Shows(h, s => s.Contains("the answer"), "the turn's text never landed behind the panel");
        h.Keys.Line("/quit");
        await run;
    }

    //a Space that reached the setter would take the name out of the off list on disk, so the removed row refuses it before
    [Fact]
    public async Task SPACE_ON_A_REMOVED_ROW_CHANGES_NEITHER_THE_FLAG_NOR_THE_FILE()
    {
        var home = new Home(_home);
        home.Armed.Remove("cards");
        var before = File.ReadAllBytes(Path.Combine(_home, "gatto.json"));
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Shows(h, s => s.Contains("removed, off until gatto closes") && !s.Contains("Space on or off"), "the removed row named Space or never said it was removed");
        await Press(h, Space);
        await Task.Delay(200);
        Assert.Empty(home.Sets);
        Assert.False(home.Armed.IsOn("cards"));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_home, "gatto.json")));
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //a session that inherited gatto's variable is a model's shell call away, so the toggle says the refusal under its row and moves nothing
    [Fact]
    public async Task UNDER_THE_REFUSAL_SPACE_SAYS_IT_UNDER_THE_ROW_AND_MOVES_NOTHING()
    {
        var home = new Home(_home) { Facts = new(SessionVariable: true, StdinRedirected: false) };
        var before = File.ReadAllBytes(Path.Combine(_home, "gatto.json"));
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Press(h, Space);
        await Shows(h, s => s.Contains("turning a source on or off runs only at a terminal"), "the refusal never showed under the row");
        Assert.True(home.Armed.IsOn("cards"));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_home, "gatto.json")));
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //no row of the panel names Enter, and the panel returns no chosen row a caller could read as a command
    [Fact]
    public async Task ENTER_ON_A_ROW_LEAVES_THE_PANEL_OPEN()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        await Press(h, EnterKey);
        await Task.Delay(200);
        await Shows(h, s => s.Contains("web_search") && s.Contains("Esc close"), "Enter closed the panel");
        Assert.Empty(home.Sets);
        await Press(h, Esc);
        await Release(h);
        Assert.Empty(h.Client.Requests);
        h.Keys.Line("/quit");
        await run;
    }

    //a source that joins the folder under the open panel re-enters it with its row, a one-row move or none included
    [Fact]
    public async Task A_SOURCE_PLANTED_WHILE_THE_PANEL_IS_OPEN_SHOWS_AS_A_ROW()
    {
        var home = new Home(_home);
        var h = Harness(home);
        var run = h.RunAsync(60_000);

        await ToExtensions(h);
        home.Planted = "zz_new";
        await Shows(h, s => s.Contains("zz_new") && s.Contains("Esc close"), "the planted source never showed under the open panel");
        await Press(h, Down);
        await Shows(h, s => s.Contains("zz_new") && s.Contains("Esc close"), "the panel closed on the key after the source arrived");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }
}
