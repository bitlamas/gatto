using Gatto.Core.Home;
using System.Net;
using System.Text;
using Gatto.Cli;
using Gatto.Cli.Diagnose;
using Gatto.Cli.Install;
using Gatto.Cli.Update;
using Gatto.Terminal;
using Gatto.Terminal.Tests.Fakes;

namespace Gatto.Tests.Setup;

//the command surface resolves its seams through CommandContext. raw stdout must stay empty on a themed step, and each step asserts its own screen body.
[Collection("e2e")]     //the Console.SetOut change is process-global, so this class never runs in parallel.
public class CommandWalkTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-cmdwalk-").FullName;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;

    public void Dispose()
    {
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    //always build a rich terminal, a detected theme is null in a test process and the check judges the designed product.
    private static Theme Themed => new(new TermCaps(true, true));

    private sealed record Rendered(string Screen, string Raw, string Err, int Exit);

    //run the real command through the real entry point, capturing the screen and raw stdout separately (one writer would hide a raw write).
    private Rendered Run(params string[] argv)
    {
        var screen = new StringWriter();
        var raw = new StringWriter();
        var err = new StringWriter();
        Console.SetOut(raw);
        Console.SetError(err);
        try
        {
            var ctx = new CommandContext(screen, _home, Interactive: true, Themed);
            var exit = GattoApp.RunAsync(argv, ctx).GetAwaiter().GetResult();
            return new Rendered(screen.ToString(), raw.ToString(), err.ToString(), exit);
        }
        finally
        {
            Console.SetOut(_origOut);
            Console.SetError(_origErr);
        }
    }

    //the non-blank rows with escapes stripped, so a row's start can be read without paint in the way.
    private static string[] Rows(string screen) =>
        [.. screen.Replace("\r\n", "\n").Split('\n')
            .Select(TermText.StripAnsiForWidth)
            .Where(r => r.Trim().Length > 0)];

    [Fact]
    public void HELP_STAYS_RAW_AND_BYTE_PURE_and_never_touches_the_seam()
    {
        //the help banner is plain by contract (stdout for --help, stderr for a usage error), so this step's oracle reads the raw capture.
        var r = Run("--help");

        Assert.Equal(0, r.Exit);
        Assert.Equal("", r.Screen);                          //the seam received nothing.
        Assert.Contains("usage: gatto", r.Raw);
        Assert.DoesNotContain('\u001b', r.Raw);              //the banner stays byte-pure, a script reads it.
    }

    //the body of start is asserted at the ServeManager seam over a fake process. this drive tests the real cli and can't fake a running server.
    [Theory]
    [InlineData("stop")]
    [InlineData("status")]
    [InlineData("start")]
    public void A_THEMED_SERVE_STEP_LEAVES_RAW_STDOUT_EMPTY(string subcommand)
    {
        //everything the screen showed must arrive through the seam, a raw write on this path shows up in the raw capture.
        var r = Run("serve", subcommand);

        Assert.Equal("", r.Raw);
    }

    [Fact]
    public void SERVE_STOP_SPEAKS_ONE_VISUAL_LANGUAGE_banner_and_body_alike()
    {
        //the raw capture can't see this class, so it is asserted on the render. banner and body share one margin, a self-indenting row would speak a second language.
        var r = Run("serve", "stop");
        var rows = Rows(r.Screen);

        Assert.Contains(rows, row => row.Contains("not serving"));
        Assert.All(rows, row =>
            Assert.False(row.StartsWith(' '), "a row indented itself: '" + row + "'"));
    }

    [Fact]
    public void SERVE_STATUS_JSON_NEVER_MEETS_THE_ADAPTER()
    {
        //machine-readable output takes no banner, no indent and no closing row, a parser reads this.
        var r = Run("serve", "status", "--json");

        Assert.Equal("", r.Raw);
        Assert.EndsWith("}\n", r.Screen.Replace("\r\n", "\n"), StringComparison.Ordinal);
        //don't trim before this check, trimming removes the gutter it exists to detect.
        var body = Rows(r.Screen)[0];
        Assert.StartsWith("{", body);
        Assert.DoesNotContain('\u001b', r.Screen);
    }

    private sealed class ScriptedKeys(IEnumerable<ConsoleKeyInfo> keys) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(keys);
        public bool KeyAvailable => false;
        public ConsoleKeyInfo ReadKey() => _q.Count > 0
            ? _q.Dequeue()
            : throw new InvalidOperationException("the walk scripted too few keys");
    }

    //each fake records that it was asked and returns a scripted outcome, so the log must hold exactly the scripted acts.
    private sealed class RecordedActs
    {
        public List<string> Log { get; } = [];
        public string? PathProblem { get; set; }
        public IReadOnlyList<RemovalFailure> TreeFailures { get; set; } = [];

        public UninstallActs Seam => new(
            dir => { Log.Add("remove-path:" + dir); return PathProblem; },
            //the log records the keep set, so it shows whether the map's promise reached the deed.
            (home, keep) =>
            {
                Log.Add("remove-tree:" + home
                    + (keep.Count > 0 ? " keep:" + string.Join(";", keep) : " keep:none"));
                return TreeFailures;
            },
            (dir, _) => Log.Add("arm-sweeper:" + dir),
            home => Log.Add("end-inbox-hooks:" + home),
            () => { Log.Add("remove-login-key"); return RemoveKey(); },
            (home, binary) => Manager(home, binary));

        public Func<string?> RemoveKey { get; set; } = () => null;

        //a home with no server process, so a walk that plants no live record reaches no real process
        public Func<string, string, Gatto.Roles.Serve.ServeManager> Manager { get; init; } =
            (home, binary) => new(home, binary, lookup: _ => null);
    }

    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);

    //the supplied facts stage an installed gatto on the path, so the tail can render without a real installation.
    private (string Screen, string Painted, RecordedActs Acts, int Exit) Uninstall(
        bool deleteHome, string? pathProblem = null,
        IReadOnlyList<int>? siblings = null, IReadOnlyList<RemovalFailure>? treeFailures = null,
        ConsoleKeyInfo[]? script = null, Func<string, string, Gatto.Roles.Serve.ServeManager>? manager = null,
        Func<bool, bool>? key = null, bool keyShared = false, Func<string?>? removeKey = null, TimeSpan? quiet = null)
    {
        var installDir = Path.Combine(_home, "installdir");
        var site = new UninstallSite(installDir,
            new InstallFacts(ExePresent: true, ExeBytes: 42_000_000, OnPath: true, LoginKeyShared: keyShared),
            siblings ?? [], key);
        var acts = manager is null
            ? new RecordedActs { PathProblem = pathProblem, TreeFailures = treeFailures ?? [] }
            : new RecordedActs { PathProblem = pathProblem, TreeFailures = treeFailures ?? [], Manager = manager };
        acts.RemoveKey = removeKey ?? (() => null);
        var surface = new RecordingSurface { Width = 80 };
        var screen = new StringWriter();
        var raw = new StringWriter();
        var err = _uninstallErr = new StringWriter();
        //keep is index 0, the safe default, so a down press is needed to remove the home or to confirm.
        ConsoleKeyInfo[] keys = script ?? (deleteHome
            ? [Down, Enter, Down, Enter]
            : [Enter, Down, Enter]);

        Console.SetOut(raw);
        Console.SetError(err);
        try
        {
            var ctx = new CommandContext(screen, _home, Interactive: true, Themed,
                Screen: surface, Keys: new ScriptedKeys(keys));
            var exit = UninstallCommand.RunUninstallAsync(ctx, site, acts.Seam, quiet ?? TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();   //long, so a busy machine brings no wait row a test did not ask for
            Assert.Equal("", raw.ToString());        //the raw capture must stay empty on the uninstall screens too.
            return (screen.ToString(), surface.Text, acts, exit);
        }
        finally
        {
            Console.SetOut(_origOut);
            Console.SetError(_origErr);
        }
    }

    private StringWriter _uninstallErr = new();

    [Fact]
    public void THE_KEYRINGS_KEY_GOES_AFTER_THE_LOGINS_IT_OPENS()
    {
        var (screen, _, acts, _) = Uninstall(deleteHome: true, key: _ => true);

        Assert.Contains("goes  the key to your extensions' logins\n      your keyring, as gatto extension secrets", string.Join("\n", Rows(screen).Select(r => r.TrimEnd())), StringComparison.Ordinal);
        Assert.True(acts.Log.IndexOf("remove-login-key") > acts.Log.FindIndex(l => l.StartsWith("remove-tree:", StringComparison.Ordinal)));
        Assert.DoesNotContain("waiting for", screen, StringComparison.Ordinal);
        Assert.Equal("", _uninstallErr.ToString());
    }

    //keeping the logins keeps their key, and so does another gatto folder that uses it
    [Theory]
    [InlineData(false, false, "stays the key to your extensions' logins")]
    [InlineData(true, true, "stays the key to your extensions' logins, which another gatto folder uses")]
    public void THE_KEYRINGS_KEY_STAYS_WHILE_A_LOGIN_NEEDS_IT(bool deleteHome, bool shared, string row)
    {
        var asked = new List<bool>();
        var (screen, _, acts, _) = Uninstall(deleteHome, key: removing => { asked.Add(removing); return true; }, keyShared: shared);

        Assert.Equal([false], asked);   //a key that stays either way is not worth a password window
        Assert.Contains(Rows(screen), r => r.TrimEnd() == row);
        Assert.DoesNotContain("remove-login-key", acts.Log);
        Assert.DoesNotContain(acts.Log, l => l.Contains("keyring", StringComparison.Ordinal));   //its row is no path, so the removal is not told to keep it
    }

    [Fact]
    public void A_KEY_THAT_WOULD_NOT_GO_IS_SAID_WITH_WHERE_TO_REMOVE_IT()
    {
        var (screen, _, _, _) = Uninstall(deleteHome: true, key: _ => true, removeKey: () => "the keyring is locked");

        Assert.DoesNotContain("waiting for", screen, StringComparison.Ordinal);   //it answered at once, so there was no wait to name
        Assert.Contains(Rows(screen), r => r == "it is still in your keyring. Remove it in the keyring's own program.");
        Assert.Equal("! couldn't remove gatto extension secrets: the keyring is locked", _uninstallErr.ToString().Trim());
    }

    //a keyring can open its password window at either question, and both come after the first screen
    [Fact]
    public void A_KEYRING_THAT_TAKES_ITS_TIME_IS_NAMED_WHILE_GATTO_WAITS()
    {
        var slow = TimeSpan.FromMilliseconds(300);
        var asked = new List<bool>();
        var (screen, _, acts, _) = Uninstall(deleteHome: true, key: removing => { asked.Add(removing); Thread.Sleep(slow); return true; }, removeKey: () => { Thread.Sleep(slow); return null; }, quiet: TimeSpan.FromMilliseconds(20));

        Assert.Equal([true], asked);
        Assert.Equal(2, Rows(screen).Count(r => r == "waiting for your keyring."));
        Assert.Contains("remove-login-key", acts.Log);
        Assert.Equal("", _uninstallErr.ToString());
    }

    [Fact]
    public void WITH_NO_KEY_THERE_IS_NO_ROW_AND_NOTHING_TO_REMOVE()
    {
        var (screen, _, acts, _) = Uninstall(deleteHome: true, key: _ => false);

        Assert.DoesNotContain("keyring", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("remove-login-key", acts.Log);
    }

    [Fact]
    public void A_LOGIN_THAT_WOULD_NOT_GO_KEEPS_ITS_KEY()
    {
        Directory.CreateDirectory(Path.Combine(_home, "secrets"));
        File.WriteAllBytes(Path.Combine(_home, "secrets", "x.bin"), [1]);
        var (_, _, acts, _) = Uninstall(deleteHome: true, key: _ => true);

        Assert.DoesNotContain("remove-login-key", acts.Log);
        Assert.Contains("gatto extension secrets stays in your keyring", _uninstallErr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void UNINSTALL_WALKS_TO_THE_END_AND_TOUCHES_NOTHING_REAL()
    {
        var (screen, painted, acts, exit) = Uninstall(deleteHome: false);

        Assert.Equal(0, exit);
        //the log has no remove-tree, the user kept the home, so keeping is honoured by the deed as well as the map.
        Assert.Equal(
            ["end-inbox-hooks:" + _home,
             "remove-path:" + Path.Combine(_home, "installdir"),
             "arm-sweeper:" + Path.Combine(_home, "installdir")],
            acts.Log);
        //the two closing sentences are plain rows at column zero, the layer's default voice.
        Assert.Contains("Also remove your settings", painted);
        Assert.Contains("Go ahead with the removals above?", painted);
        var rows = Rows(screen);
        Assert.Contains(rows, r => r == "gatto is off your PATH.");
        Assert.Contains(rows, r => r == "the program file removes itself as this exits.");
        //the frame's closing row is filtered out by Rows, so it is read off the screen itself.
        Assert.EndsWith("\n\n", screen.Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    private sealed class WalkProc(int pid) : Gatto.Roles.Serve.ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool Killed { get; private set; }
        public bool HasExited => Killed;
        public string ProcessName => "llama-server";
        public void Kill() => Killed = true;
    }

    //two live servers planted out of order, so the questions follow the records' order and a stop reaches only the one chosen
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UNINSTALL_ASKS_ONCE_PER_SERVER_AND_STOPS_THE_ONES_CHOSEN(bool leaveB)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local"}""");
        WalkProc a = new(7001), b = new(7002);
        Gatto.Tests.Fakes.ServeRecords.Plant(_home, "b-model", """{"pid":7002,"model":"b-model","port":1236,"started":"2026-09-15T12:00:00Z"}""");
        Gatto.Tests.Fakes.ServeRecords.Plant(_home, "a-model", """{"pid":7001,"model":"a-model","port":1235,"started":"2026-09-15T12:00:00Z"}""");
        ConsoleKeyInfo[] keys = leaveB ? [Enter, Down, Enter, Enter, Down, Enter] : [Enter, Enter, Enter, Down, Enter];

        var (screen, painted, _, exit) = Uninstall(deleteHome: false, script: keys,
            manager: (home, binary) => new(home, binary, lookup: pid => new[] { a, b }.FirstOrDefault(p => p.Pid == pid && !p.Killed)));

        Assert.Equal(0, exit);
        var askA = painted.IndexOf("Stop the llama-server gatto started for a-model?", StringComparison.Ordinal);
        var askB = painted.IndexOf("Stop the llama-server gatto started for b-model?", StringComparison.Ordinal);
        Assert.True(askA >= 0 && askB > askA, painted);
        var rows = Rows(screen);
        Assert.Contains(rows, r => r.Contains("stops", StringComparison.Ordinal) && r.Contains("llama-server for a-model", StringComparison.Ordinal));
        Assert.Equal(!leaveB, rows.Any(r => r.Contains("stops", StringComparison.Ordinal) && r.Contains("llama-server for b-model", StringComparison.Ordinal)));
        Assert.True(a.Killed);
        Assert.Equal(!leaveB, b.Killed);
        Assert.Equal(leaveB, rows.Any(r => r.Contains("llama-server for b-model is still running on port 1236", StringComparison.Ordinal)));
    }

    //uninstall opens a conversation, so it must show the full banner. the interactive flag matters, a piped run writes only an error.
    [Fact]
    public void UNINSTALL_OPENS_WITH_THE_FULL_BANNER()
    {
        var (screen, _, _, _) = Uninstall(deleteHome: false);
        var g = CommandBanner.GlyphsFor(_home);
        //read through the ansi stripper, the themed drive paints the identity line (a plain substring is absent from a screen that draws it perfectly).
        var rows = Rows(screen);

        foreach (var line in Gatto.Repl.Render.Chrome.Cats.For(null, g).Split('\n'))
            Assert.Contains(rows, r => r.Contains(line.TrimEnd('\r'), StringComparison.Ordinal));
        Assert.Contains(rows,
            r => r.StartsWith($"gatto uninstall {g.Dot} v", StringComparison.Ordinal));
    }

    //the banner assertions are all contains, so this shows they fail when the art is absent.
    [Fact]
    public void AND_THE_BANNER_MATCHER_FAILS_ON_A_SCREEN_WITHOUT_ONE()
    {
        var g = CommandBanner.GlyphsFor(_home);
        var earLine = Gatto.Repl.Render.Chrome.Cats.For(null, g).Split('\n')[0].TrimEnd('\r');

        Assert.DoesNotContain(earLine, "Also remove your settings", StringComparison.Ordinal);
    }

    [Fact]
    public void REMOVING_THE_HOME_TOO_IS_A_DEED_not_only_a_map_row()
    {
        var (_, _, acts, exit) = Uninstall(deleteHome: true);

        Assert.Equal(0, exit);

        //assert that the deed was told what to keep, a run with no keep set destroys weights the map promised.
        var deed = Assert.Single(acts.Log, l => l.StartsWith("remove-tree:" + _home, StringComparison.Ordinal));
        Assert.Contains("keep:", deed);

        //the keep is exactly the map's stays paths under the home, and this home has no weights, so keep:none is the honest expectation.
        Assert.Contains("keep:none", deed);
    }

    [Fact]
    public void A_SIBLING_GATTO_AND_A_PARTIAL_REMOVAL_BOTH_REACH_THE_SCREEN()
    {
        //assert on the render, the screen is the unit, and the stub shows a failure and a success on one screen.
        var failure = new RemovalFailure(Path.Combine(_home, "extensions", ".cache", "a.dll"),
            "Access to the path is denied.");
        var (screen, _, _, exit) = Uninstall(deleteHome: true, siblings: [11704],
            treeFailures: [failure]);

        Assert.Equal(0, exit);
        var rows = Rows(screen);

        //the discovery comes before the confirm, it changes what a yes will achieve.
        Assert.Contains(rows, r => r.Contains("another gatto is running") && r.Contains("11704"));

        //the outcome is shown after the deed.
        Assert.Contains(rows, r => r.Contains("NOT fully removed"));

        //never recommend the command this run deleted, the header holds the words the user typed so the identity line is excluded by name.
        var identity = " " + CommandBanner.GlyphsFor(_home).Dot + " v";
        var body = rows.Where(r => !r.Contains(identity, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(body, r => r.Contains("gatto uninstall"));
        Assert.Contains(rows, r => r.Contains("gatto uninstall"));   //the header holds the words the user typed, so it still matches here.

        //these rows reach the screen through the designed surface and share its margin, so cli.Say writes them.
        foreach (var r in rows.Where(r => r.Contains("another gatto is running")
                                          || r.Contains("NOT fully removed")))
            Assert.False(r.StartsWith(' '), "a row indented itself: '" + r + "'");
    }

    [Fact]
    public void A_QUIET_MACHINE_SAYS_NEITHER_THING()
    {
        //a sentence always printed is computed from nothing, and another gatto is running on a quiet machine names a discovery about nothing.
        var (screen, _, _, _) = Uninstall(deleteHome: true);
        var rows = Rows(screen);

        Assert.DoesNotContain(rows, r => r.Contains("another gatto is running"));
        Assert.DoesNotContain(rows, r => r.Contains("NOT fully removed"));
    }

    [Fact]
    public void A_FAILED_PATH_REMOVAL_NEVER_CLAIMS_GATTO_IS_OFF_YOUR_PATH()
    {
        //the sentence must be computed from the outcome of the deed, computing it from the pre-state claims success over a failed removal.
        var (screen, _, acts, exit) = Uninstall(deleteHome: false, pathProblem: "couldn't read your PATH");

        Assert.Equal(0, exit);
        Assert.Contains("remove-path:" + Path.Combine(_home, "installdir"), acts.Log);
        Assert.DoesNotContain("gatto is off your PATH", screen);
        //the exe line still renders: it is a different deed with a different outcome.
        Assert.Contains(Rows(screen), r => r == "the program file removes itself as this exits.");
    }

    //a canned transport lets the drive render doctor with no live endpoint. the stub answers only /v1/models (a fake that answers everything hides which calls run).
    private sealed class StubTransport(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    //the transport and the update check are seams through DoctorProbes, and the raw capture must stay empty. the test stays async, blocking breaks the analyzer rule.
    [Fact]
    public async Task DOCTOR_RENDERS_THROUGH_THE_SEAM_AND_LEAVES_RAW_STDOUT_EMPTY()
    {
        var transport = new StubTransport(HttpStatusCode.OK, """{"data":[{"id":"test-model"}]}""");
        var screen = new StringWriter();
        var raw = new StringWriter();
        var err = new StringWriter();
        Console.SetOut(raw);
        Console.SetError(err);
        try
        {
            var ctx = new CommandContext(screen, _home, Interactive: true, Themed);
            var exit = await DoctorCommand.RunDoctorAsync(ctx,
                new DoctorProbes(transport, _ => Task.FromResult<UpdateState?>(null)));

            Assert.Equal("", raw.ToString());              //the raw capture must stay empty on doctor too.
            var rows = Rows(screen.ToString());
            Assert.NotEmpty(rows);
            //the banner sits at column zero by design, and every diagnostic row uses the layer's grammar.
            Assert.Contains(rows, r => r.Contains("gatto", StringComparison.Ordinal));
            //the exit code is only range-checked, a temp home fails several doctor checks so an exact code would test the fixture.
            Assert.InRange(exit, 0, 1);
        }
        finally
        {
            Console.SetOut(_origOut);
            Console.SetError(_origErr);
        }
    }
}
