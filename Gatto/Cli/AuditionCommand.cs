using System.ComponentModel;
using System.Runtime.Versioning;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Core.Sandbox;
using Gatto.Roles.Audition.Work;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli;

//a test's hand on what the work audition takes from the machine. keys of its own are a terminal
internal sealed record WorkHand(ServeManager? Manager = null, TimeSpan? ReadyBudget = null, WorkOptions? Options = null, IKeySource? Keys = null, ITermSurface? Screen = null, Func<string, SandboxState>? Scratch = null);

//gatto audition runs the work audition, and --lite the check, one model through its five tasks. the ink both are painted with is here
internal static class AuditionCommand
{
    //the check exits 0 for a model that passed, 1 for one that failed and 2 for a problem on our side. the local config catch keeps a harness fault from exiting 1
    internal static async Task<int> RunAuditionAsync(ParsedArgs args, WorkHand? hand = null)
    {
        var home = GattoHome.Resolve();
        GattoHome.EnsureInitialized(home);

        //the closing blank goes through cli.Close in a finally, and frameOpen keeps a refusal before the header from leaving a blank with no header
        var cli = new CliSurface(Console.Out, theme: null, glyphs: null);
        var frameOpen = false;
        try
        {
            if (!args.Lite)
                return OperatingSystem.IsWindows() ? await WorkAsync(home, args, cli, () => frameOpen = true, hand ?? new WorkHand())
                    : throw new GattoConfigException(WorkWords.WindowsOnly);

            var config = GattoConfig.Load(home);
            var modelId = args.Target ?? config.DefaultModel
                ?? throw new GattoConfigException(
                    $"gatto audition <model>: no model given and no defaults.{config.DefaultEndpoint}.model set in gatto.json");

            //the theme and Sanitize enter here, since Cli may reach Repl and Roles takes both as parameters so it never does
            var theme = CommandBanner.Chrome(home);   //output-only detection, so a redirect to a file stays byte-pure with one line per task
            var paint = InkFor(theme);
            //one glyph set is chosen for this run and shared by the header and the voice below
            var glyphs = CommandBanner.GlyphsFor(home);
            //no stamp on this header, RunAuditionAsync takes no CommandContext and threading one through would be a second seam
            CommandBanner.WriteHeader(Console.Out, theme, "audition --lite",   //the header names the command only, the report's own model row names the model
                glyphs);
            frameOpen = true;

            //a terminal is asked before a run beside another server of ours, and with none the runner refuses
            var terminal = !Console.IsInputRedirected && !Console.IsOutputRedirected;
            using var console = new AuditionConsole(Console.Out, theme is not null, paint);
            var verdict = await Gatto.Roles.Audition.AuditionRunner
                .RunAsync(home, modelId, console, CancellationToken.None,
                    engineMarks: CommandBanner.MarksFor(home),
                    //the runner is in Roles and has no vocabulary, so a serve failure is reported through ServeLines handed in here
                    serveVoice: w => new ServeLines(new CliSurface(w, null, glyphs), glyphs),
                    //the runner commits each loading rung as a note, with the words taken from LoadingRow
                    loadingWords: elapsed => LoadingRow.Words(elapsed, modelId, GattoApp.AuditionSize(home, modelId), glyphs),
                    besideOthers: terminal ? others => AskBeside(Ask(theme, glyphs, BesideFooter), others) : null);
            console.Finish();       //the ticks come down before the report goes up

            cli.Blank();
            Console.WriteLine(Gatto.Roles.Audition.AuditionReport.Render(verdict, TermText.Sanitize,
                CommandBanner.MarksFor(home), paint));

            //both badge keys come off the verdict, and a model adopted off disk keeps a null repo id
            Gatto.Roles.Audition.BadgeWriter.Write(home, verdict);
            return verdict.Pass ? 0 : 1;
        }
        //indent the failure like every other line this command prints, a message at column 0 reads as gatto crashing
        catch (GattoConfigException ex)
        {
            Problem(new CliSurface(Console.Error, theme: null, glyphs: null), ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            //a disk failure or a server that could not be started is our problem, so it exits 2 instead of reading as a verdict about the model
            Console.Error.WriteLine($"audition could not run: {ex.Message}");
            return 2;
        }
        finally
        {
            if (frameOpen) cli.Close();
        }
    }

    //the work audition, stopped by Esc or Ctrl+C. it exits 0 once the run is whole whatever its turns did, 1 when the user stopped it and 2 for a problem on our side
    [SupportedOSPlatform("windows")]
    private static async Task<int> WorkAsync(string home, ParsedArgs args, CliSurface cli, Action opened, WorkHand hand)
    {
        var modelId = WorkRunner.Admitted(home, args.Target);
        var theme = CommandBanner.Chrome(home);
        var glyphs = CommandBanner.GlyphsFor(home);
        CommandBanner.WriteHeader(Console.Out, theme, "audition", glyphs);
        opened();

        var keys = hand.Keys ?? (Console.IsInputRedirected || Console.IsOutputRedirected ? null : new ConsoleKeySource());
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            e.Cancel = true;   //gatto ends by its own path and stops a server it started
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        };
        using var console = new WorkConsole(Console.Out, theme is not null, glyphs, InkFor(theme));
        var watch = keys is null ? null : new KeyWatch(keys, stop);
        WorkRun run;
        Console.CancelKeyPress += onCtrlC;
        try
        {
            run = await WorkRunner.RunAsync(home, args.Target, args.Effort, console, console, stop.Token, hand.Options, hand.Manager, hand.ReadyBudget,
                engineMarks: CommandBanner.MarksFor(home),
                serveVoice: w => new ServeLines(new CliSurface(w, null, glyphs), glyphs),
                loadingWords: elapsed => LoadingRow.Words(elapsed, modelId, GattoApp.AuditionSize(home, modelId), glyphs),
                besideOthers: watch is null ? null : Beside, scratch: hand.Scratch);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            console.Finish();
            cli.Under("stopped before the first task. Nothing was measured.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
            //before the question below, or the watch takes its answer
            if (watch is not null) await watch.StopAsync();
            console.Finish();
        }

        var exit = Closing(cli, new CliSurface(Console.Error, theme: null, glyphs: null), run);
        if (keys is not null && run.NotWritten is null)
        {
            cli.Blank();
            if (Ask(theme, glyphs, "Esc to cancel", keys, hand.Screen)("Open the page?", ["No", "Yes"]) == 1) PageOpen.Open(PageOf(run), run.Folder, cli.Under);
        }
        return exit;

        //the question and the watch read the same keys
        bool Beside(IReadOnlyList<string> others)
        {
            watch!.Pause();
            try { return AskBeside(Ask(theme, glyphs, BesideFooter, keys, hand.Screen, stop.Token), others); }
            finally { watch.Resume(); }
        }
    }

    private static string PageOf(WorkRun run) => Path.Combine(run.Folder, ReportPage.FileName);

    private static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    //what a run ends on, under its rows, and the exit code. the page's path is the last line
    internal static int Closing(CliSurface cli, CliSurface err, WorkRun run)
    {
        var turns = run.Record.Turns;
        if (WorkWords.Count(turns) is { } count)
        {
            cli.Blank();
            cli.Under(count);
        }
        var died = run.Record.End == RunEnd.ServerDied;
        if (died)
            Problem(err, $"the server for '{run.Record.Model}' stopped during {turns.Last(t => t.Outcome == WorkOutcome.Failed).Id}. The rows above stand"
                + (turns.Any(t => t.Outcome == WorkOutcome.NotRun) ? ", and the rest were not run." : ".") + run.LastLines);
        if (run.NotWritten is { } why)
        {
            Problem(err, $"the run's folder could not be written: {why.TrimEnd('.')}. The rows above are the whole record.");
            return 2;
        }
        cli.Blank();
        if (run.ListNotWritten is { } list) cli.Under($"the list of runs could not be written: {list.TrimEnd('.')}. This run's page is whole.");
        cli.Under($"the run is in {PathWords.Home(run.Folder, Profile)}");
        cli.Under($"the page: {PathWords.Home(PageOf(run), Profile)}");
        return died ? 2 : run.Record.End == RunEnd.Stopped ? 1 : 0;
    }

    //a problem's lines are subordinate rows through CliSurface.Under, the one indent this layer writes
    private static void Problem(CliSurface err, string message)
    {
        err.Blank();
        foreach (var line in message.Split('\n')) err.Under(line.TrimEnd('\r'));
    }

    private const string BesideFooter = "Esc to cancel, nothing is measured";

    //a question of this command's, on the console unless a test has its own
    private static Install.UninstallConsent.Asker Ask(Theme? theme, GlyphSet glyphs, string footer, IKeySource? keys = null, ITermSurface? screen = null, CancellationToken cancel = default) =>
        Install.UninstallConsent.Prompter(theme, screen ?? new ConsoleSurface(), keys ?? new ConsoleKeySource(), glyphs, footer, cancel);

    //one question with no default of yes, the first row is no and Esc reads as no
    private static bool AskBeside(Install.UninstallConsent.Asker ask, IReadOnlyList<string> others)
    {
        var (names, plural) = HeldWords.Of(others);
        var question = plural
            ? $"{names} are currently loaded and they may affect the audition results. Proceed anyway?"
            : $"{names} is currently loaded and it may affect the audition results. Proceed anyway?";
        return ask(question, ["No", "Yes"]) == 1;
    }

    //maps ReportInk onto the theme, so the colour decision stays in Cli where Theme lives
    internal static Func<string, Gatto.Roles.Audition.ReportInk, string>? InkFor(Theme? theme) =>
        theme is null ? null : (text, ink) => theme.Paint(text, ink switch
        {
            Gatto.Roles.Audition.ReportInk.Ok => Theme.Ok,
            Gatto.Roles.Audition.ReportInk.Fail => Theme.Err,
            Gatto.Roles.Audition.ReportInk.Accent => Theme.Accent,
            _ => Theme.Dim,
        });
}
