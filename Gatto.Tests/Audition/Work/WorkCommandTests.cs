using System.ComponentModel;
using System.Runtime.Versioning;
using Gatto.Cli;
using Gatto.Cli.Install;
using Gatto.Core;
using Gatto.Roles.Audition.Work;
using Gatto.Terminal;
using Gatto.Terminal.Tests.Fakes;
using Gatto.Tests.Fakes;
using static Gatto.Tests.Audition.ServedHome;

namespace Gatto.Tests.Audition.Work;

//gatto audition from its words to its exit code, on an invented server, with the keys and the screen of a terminal when a test gives them
[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class WorkCommandTests : IDisposable
{
    private readonly ServedHome _home = new();
    private readonly DirectoryInfo _parent = Directory.CreateTempSubdirectory("gatto-parent-");
    private readonly string? _session = Environment.GetEnvironmentVariable(SessionIdentity.IdVariable);
    private readonly (TextWriter Out, TextWriter Error) _console = (Console.Out, Console.Error);
    private readonly List<string> _opened = [];

    private readonly TypedKeys _keys = new();
    private readonly RecordingSurface _screen = new();

    public WorkCommandTests()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", _home.Home);
        Environment.SetEnvironmentVariable(SessionIdentity.IdVariable, null);
        PageOpen.OpenOverride.Value = _opened.Add;
    }

    public void Dispose()
    {
        PageOpen.OpenOverride.Value = null;
        Console.SetOut(_console.Out);
        Console.SetError(_console.Error);
        Environment.SetEnvironmentVariable(SessionIdentity.IdVariable, _session);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        _home.Dispose();
        RunPlace.Remove(_parent.FullName);
    }

    private string Runs => Path.Combine(_home.Home, "audition", "work");
    private string Asked => TermText.StripAnsiForWidth(_screen.Text);

    private async Task<(int Exit, string[] Out, string[] Err)> Run(bool terminal, bool lookup = true)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        Console.SetOut(stdout);
        Console.SetError(stderr);
        var hand = new WorkHand(_home.Manager(lookup), Waits.Bound, new WorkOptions(Seed: 4120, ScratchParent: _parent.FullName), terminal ? _keys : null, _screen);
        var exit = await AuditionCommand.RunAuditionAsync(ArgRouter.Parse(["audition", ModelId]), hand);
        return (exit, Rows(stdout), Rows(stderr));
    }

    private static string[] Rows(StringWriter w) => [.. w.ToString().ReplaceLineEndings("\n").Split('\n').Where(r => r.Trim().Length > 0)];

    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    //a path the way the screen spells it, under the user's folder from ~
    private static string Shown(string path) => PathWords.Home(path, Profile);

    //the page of the one run is on disk, and the last row names it
    private void ThePageIsLast(string[] said)
    {
        var page = Path.Combine(Directory.GetDirectories(Runs).Single(), ReportPage.FileName);
        Assert.True(File.Exists(page));
        Assert.Equal($"  the page: {Shown(page)}", said[^1]);
    }

    //pressed once the question is on the screen, the way a person answers it
    private void Answer(string question, params ConsoleKey[] keys) => _screen.OnWrite = () =>
    {
        if (!Asked.Contains(question, StringComparison.Ordinal)) return;
        _screen.OnWrite = null;
        _keys.Press(keys);
    };

    private FakeOpenAiServer Server(params FakeResponse[] replies)
    {
        var server = new FakeOpenAiServer();
        Healthy(server);
        foreach (var reply in replies) server.Enqueue(reply);
        _home.Profile(new Uri(server.BaseUrl).Port);
        return server;
    }

    private static readonly FakeResponse[] Gives = [.. Enumerable.Repeat(Says("I can't tell."), 4)];

    private void NothingIsLeft()
    {
        Assert.True(!Directory.Exists(Runs) || Directory.GetFileSystemEntries(Runs).Length == 0);
        Assert.Empty(_parent.GetFileSystemInfos());
    }

    [WindowsFact]
    public async Task WITH_NO_TERMINAL_NOTHING_IS_ASKED_AND_THE_PAGES_PATH_IS_LAST()
    {
        await using var server = Server(Gives);
        var (exit, said, err) = await Run(terminal: false);
        var folder = Assert.Single(Directory.GetDirectories(Runs));
        Assert.Equal(0, exit);
        Assert.Empty(err);
        Assert.Contains("  gatto audition ", said[0], StringComparison.Ordinal);
        Assert.Equal(["  0 of 4 done, 1 not asked", $"  the run is in {Shown(folder)}", $"  the page: {Shown(Path.Combine(folder, ReportPage.FileName))}"], said[^3..]);
        Assert.Equal(["W1", "W1b", "W2", "W3", "W4"], said[^8..^3].Select(r => r[4..].Split(' ')[0]));
        Assert.Equal((0, "", 1), (_keys.Asked, _screen.Text, _home.Next.KillCount));
        Assert.Empty(_opened);
    }

    //the whole page of a list that can't be written is still opened, and the run counts as whole
    [WindowsFact]
    public async Task A_LIST_THAT_CANT_BE_WRITTEN_COSTS_A_ROW_AND_THE_PAGE_OPENS()
    {
        Directory.CreateDirectory(Path.Combine(Runs, IndexPage.FileName));
        await using var server = Server(Gives);
        Answer("Open the page?", ConsoleKey.DownArrow, ConsoleKey.Enter);
        var (exit, said, err) = await Run(terminal: true);
        var page = Path.Combine(Directory.GetDirectories(Runs, "2*").Single(), ReportPage.FileName);
        Assert.Equal(0, exit);
        Assert.Empty(err);
        Assert.Matches(@"^  the list of runs could not be written: .*[^.]\. This run's page is whole\.$", said[^3]);
        Assert.Equal($"  the page: {Shown(page)}", said[^1]);
        Assert.Equal([page], _opened);
        Assert.True(Asked.IndexOf("No", StringComparison.Ordinal) < Asked.IndexOf("Yes", StringComparison.Ordinal));
    }

    [WindowsFact]
    public async Task ESC_DURING_A_TURN_STOPS_THE_RUN_AND_KEEPS_IT()
    {
        await using var server = Server();
        using var asked = new ManualResetEventSlim();
        //the first request after the probe is the turn's, and it gets no answer before the question is up
        void Next() => server.OnNextRequest = () =>
        {
            if (!server.PropsCalled)
            {
                Next();
                return;
            }
            _keys.Press(ConsoleKey.Escape);
            asked.Wait(Waits.Bound);
        };
        Next();
        _screen.OnWrite = () =>
        {
            if (!Asked.Contains("Open the page?", StringComparison.Ordinal)) return;
            _screen.OnWrite = null;
            _keys.Press(ConsoleKey.Enter);
            asked.Set();
        };
        var (exit, said, err) = await Run(terminal: true);
        Assert.Equal(1, exit);
        Assert.Empty(err);
        Assert.Equal("  1 stopped, 4 not run", said[^3]);
        Assert.StartsWith("    W1   fix a script        stopped  ", said[^8], StringComparison.Ordinal);
        ThePageIsLast(said);
        Assert.Empty(_opened);
        Assert.Equal(1, _home.Next.KillCount);
        Assert.Empty(_parent.GetFileSystemInfos());
    }

    //nothing answers on the port, so the load lasts until the key
    [WindowsFact]
    public async Task ESC_WHILE_THE_SERVER_LOADS_LEAVES_NO_RUN()
    {
        _home.OnSpawn = () => _keys.Press(ConsoleKey.Escape);
        var (exit, said, err) = await Run(terminal: true);
        Assert.Equal(1, exit);
        Assert.Empty(err);
        Assert.Equal("  stopped before the first task. Nothing was measured.", said[^1]);
        Assert.Equal(("", 1), (_screen.Text, _home.Next.KillCount));
        NothingIsLeft();
    }

    [WindowsFact]
    public async Task A_SERVER_THAT_DIES_WHILE_LOADING_IS_TOLD_WITH_ITS_LAST_LINES()
    {
        ServeRecords.PlantLog(_home.Home, ModelId, "load_model: loading\nalloc of 21474836480 failed");
        var (exit, _, err) = await Run(terminal: true, lookup: false);
        Assert.Equal(2, exit);
        Assert.Equal($"  the server for '{ModelId}' exited while loading the model. Nothing was measured.", err[0]);
        Assert.Equal("    alloc of 21474836480 failed", err[^1]);
        Assert.Equal("", _screen.Text);
        NothingIsLeft();
    }

    //a start the system refuses is no word about the model and no stop
    [WindowsFact]
    public async Task A_SERVER_THAT_CANT_BE_STARTED_EXITS_2()
    {
        _home.OnSpawn = () => throw new Win32Exception(5, "access is denied");
        var (exit, _, err) = await Run(terminal: true);
        Assert.Equal(2, exit);
        Assert.Equal(["audition could not run: access is denied"], err);
        NothingIsLeft();
    }

    [WindowsFact]
    public async Task A_SERVER_THAT_DIES_IN_A_TURN_EXITS_2_AND_THE_PAGE_IS_THERE()
    {
        await using var server = Server(new FakeResponse(Frames: [Frame(new { content = "I will " }), "never sent"], DropAfterFrames: 1));
        ServeRecords.PlantLog(_home.Home, ModelId, "slot 0: processing\nalloc of 21474836480 failed");
        void Next() => server.OnNextRequest = () =>
        {
            if (server.PropsCalled) _home.Next.HasExited = true;
            else Next();
        };
        Next();
        Answer("Open the page?", ConsoleKey.Escape);
        var (exit, said, err) = await Run(terminal: true);
        Assert.Equal(2, exit);
        Assert.Equal($"  the server for '{ModelId}' stopped during W1. The rows above stand, and the rest were not run.", err[0]);
        Assert.Equal("    alloc of 21474836480 failed", err[^1]);
        Assert.Equal("  1 failed, 4 not run", said[^3]);
        ThePageIsLast(said);
        Assert.Empty(_opened);
    }

    //a folder stands where the page would be written
    [WindowsFact]
    public async Task A_FOLDER_THAT_CANT_BE_WRITTEN_EXITS_2_AND_ASKS_NOTHING()
    {
        await using var server = Server(Gives);
        _home.OnSpawn = () => Directory.CreateDirectory(Path.Combine(Directory.GetDirectories(Runs).Single(), ReportPage.FileName));
        var (exit, said, err) = await Run(terminal: true);
        Assert.Equal(2, exit);
        Assert.Matches(@"^  the run's folder could not be written: .*[^.]\. The rows above are the whole record\.$", Assert.Single(err));
        Assert.Equal("  0 of 4 done, 1 not asked", said[^1]);
        Assert.Equal("", _screen.Text);
    }

    //the question gets the key and not the watch, which would have called it a stop
    [WindowsFact]
    public async Task ANOTHER_SERVER_IS_ASKED_ABOUT_AND_THE_WATCH_LEAVES_THE_ANSWER()
    {
        _home.Plant("vintor-3", 4021, 1234);
        Answer("vintor-3 is currently loaded", ConsoleKey.Escape);
        var (exit, _, err) = await Run(terminal: true);
        Assert.Equal((2, 0), (exit, _home.Spawned));
        Assert.Equal(["  nothing was measured"], err);
        NothingIsLeft();
    }

    [WindowsFact]
    public async Task ANOTHER_SERVER_WITH_NO_ONE_TO_ASK_REFUSES_THE_RUN()
    {
        _home.Plant("vintor-3", 4021, 1234);
        var (exit, _, err) = await Run(terminal: false);
        Assert.Equal((2, 0), (exit, _home.Spawned));
        Assert.StartsWith($"  vintor-3 is the running server, so the work audition for '{ModelId}' could not start one.", Assert.Single(err), StringComparison.Ordinal);
        NothingIsLeft();
    }

    //a break is no key, so a question it left open would wait for one
    [Fact]
    public void A_CANCEL_ENDS_A_QUESTION_THAT_WAITS()
    {
        using var stop = new CancellationTokenSource();
        var keys = new ConsoleKeySource(() => false, () => throw new InvalidOperationException("a read with no key typed"));
        _screen.OnWrite = stop.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() => UninstallConsent.Prompter(null, _screen, keys, GlyphSet.Ascii, "", stop.Token)("go on?", ["No", "Yes"]));
    }

    //five turns that all ended, the last by the server's death, so no rest is named
    [Fact]
    public void A_SERVER_THAT_DIES_IN_THE_LAST_TURN_LEFT_NOTHING_OUT()
    {
        var (said, err) = (new StringWriter(), new StringWriter());
        var run = WorkRecords.Whole();
        var died = run with { End = RunEnd.ServerDied, Turns = [.. run.Turns.Take(4), run.Turns[4] with { Outcome = WorkOutcome.Failed, Line = "the server stopped" }] };
        Assert.Equal(2, AuditionCommand.Closing(new CliSurface(said, null, null), new CliSurface(err, null, null), new WorkRun(died, "runs", null, null)));
        Assert.Equal(["  the server for 'kelmor-9b' stopped during W4. The rows above stand."], Rows(err));
        Assert.Equal("  1 of 2 done, 2 cut, 1 failed", Rows(said)[0]);
    }

    //the same fold the session prints a path with, so the rows read from ~ and a run elsewhere prints whole
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void THE_RUNS_TWO_PATHS_READ_FROM_TILDE_UNDER_THE_USERS_FOLDER(bool underProfile)
    {
        var said = new StringWriter();
        var folder = underProfile ? Path.Combine(Profile, "kelmor", "runs") : OsPath.Of(@"Q:\kelmor\runs");
        var shown = underProfile ? OsPath.Of(@"~\kelmor\runs") : folder;
        AuditionCommand.Closing(new CliSurface(said, null, null), new CliSurface(new StringWriter(), null, null), new WorkRun(WorkRecords.Whole(), folder, null, null));
        Assert.Equal([$"  the run is in {shown}", $"  the page: {Path.Combine(shown, ReportPage.FileName)}"], Rows(said)[^2..]);
    }
}
