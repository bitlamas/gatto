using System.Runtime.Versioning;
using Gatto.Cli;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Terminal;
using Gatto.Tests.Copy;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
public sealed class WorkConsoleTests
{
    private static readonly Measures Took = WorkRecords.Whole().Turns[0].Measures!;

    private static TurnRecord Turn(string id, string label, WorkOutcome outcome, int seconds = 0) =>
        new(id, label, outcome) { Measures = seconds > 0 ? Took with { Wall = TimeSpan.FromSeconds(seconds) } : null };

    private static void Tell(WorkConsole console, IReadOnlyList<TurnRecord> turns)
    {
        for (var i = 0; i < turns.Count; i++) console.Ended(turns, i);
    }

    //every outcome once and each kind of cut, more turns than a set has
    private static readonly TurnRecord[] Every =
    [
        Turn("W1", "fix a script", WorkOutcome.Done, 252),
        Turn("W1b", "amend it", WorkOutcome.NotDone, 61),
        Turn("W2", "check claims", WorkOutcome.Cut, 1_833) with { Cut = WorkStop.Tokens },
        Turn("W2", "check claims", WorkOutcome.Cut, 402) with { Cut = WorkStop.Stall, Waited = TimeSpan.FromSeconds(182) },
        Turn("W2", "check claims", WorkOutcome.Cut, 2_950) with { Cut = WorkStop.Rounds },
        Turn("W3", "numbers from a log", WorkOutcome.Cut, 700) with { Cut = WorkStop.Tool, Waited = TimeSpan.FromMinutes(10) },
        Turn("W3", "numbers from a log", WorkOutcome.Failed, 90) with { Line = "the reply was cut short" },
        Turn("W1", "fix a script", WorkOutcome.Cut, 1_240) with { Cut = WorkStop.Tokens },
        Turn("W1b", "amend it", WorkOutcome.NotAsked),
        Turn("W3", "numbers from a log", WorkOutcome.Stopped, 12),
        Turn("W2", "check claims", WorkOutcome.NotRun),
        Turn("W3", "numbers from a log", WorkOutcome.NotRun) with { Line = "sandbox did not start: the task's folder could not take the grant (Access is denied)" },
        Turn("W4", "use a service", WorkOutcome.NotRun) with { Line = "powershell.exe: Unable to connect to the remote server" },
    ];

    [Theory]
    [InlineData(CorpusMode.Dark)]
    [InlineData(CorpusMode.Plain)]
    public void THE_ROWS_OF_A_RUN_WITH_EVERY_OUTCOME(CorpusMode mode)
    {
        var w = new StringWriter();
        using (var console = new WorkConsole(w, rich: false, CorpusDriver.Glyphs, AuditionCommand.InkFor(CorpusDriver.ThemeFor(mode)), windowWidth: () => 100))
        {
            console.Unreached("powershell.exe: Unable to connect to the remote server");
            console.Report(AuditionProgress.Reading("kelmor-9b-Q4_K_M.gguf"));
            console.Report(AuditionProgress.Note("starting kelmor-9b" + CorpusDriver.Glyphs.Ellipsis));
            console.Started(new WorkTurn("W1", "fix a script"), 0, 5);
            Tell(console, Every);
        }
        CopyGolden.Check($"work-rows-{mode}", CorpusDriver.Visible(w.ToString()));
    }

    private static string Last(StringWriter w) => w.ToString().Split('\r')[^1];

    [Fact]
    public void A_RUNNING_TURN_HAS_ONE_LIVE_ROW_WITH_ITS_TIME()
    {
        var (w, ran) = (new StringWriter(), TimeSpan.Zero);
        using var console = new WorkConsole(w, rich: true, GlyphSet.Unicode, windowWidth: () => 100, ran: () => ran);
        console.Started(new WorkTurn("W1b", "amend it"), 1, 5);
        Assert.Equal("  (2 of 5) amend it\u2026 <1s", Last(w));
        ran = TimeSpan.FromSeconds(65);
        console.Paint();
        Assert.Equal("  (2 of 5) amend it\u2026 1m 5s", Last(w));
        Assert.DoesNotContain("\n", w.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_ROW_IS_WRITTEN_ONCE_AND_STAYS()
    {
        var w = new StringWriter();
        using var console = new WorkConsole(w, rich: true, GlyphSet.Unicode, windowWidth: () => 100);
        console.Started(new WorkTurn("W1", "fix a script"), 0, 5);
        console.Ended([Turn("W1", "fix a script", WorkOutcome.Done, 252)], 0);
        var kept = w.ToString();
        Assert.Equal("  \u2713 W1   fix a script        done  4m 12s" + Environment.NewLine, kept[(kept.TrimEnd().LastIndexOf('\r') + 1)..]);
        //a tick that was on its way when the turn ended
        console.Paint();
        console.Finish();
        Assert.Equal(kept, w.ToString());
    }

    [Fact]
    public void A_LOG_HAS_THE_ROWS_AND_NOTHING_LIVE()
    {
        var w = new StringWriter();
        using var console = new WorkConsole(w, rich: false, GlyphSet.Ascii);
        console.Started(new WorkTurn("W1", "fix a script"), 0, 5);
        console.Paint();
        Assert.Equal("", w.ToString());
        console.Ended([Turn("W1", "fix a script", WorkOutcome.NotDone, 252)], 0);
        Assert.Equal("  x W1   fix a script        not done  4m 12s" + Environment.NewLine, w.ToString());
    }

    //the empty row stands once, between the load's rows and the first turn
    [Fact]
    public void THE_LOADS_ROWS_STAND_APART_FROM_THE_TURNS()
    {
        var w = new StringWriter();
        using var console = new WorkConsole(w, rich: false, GlyphSet.Ascii);
        console.Report(AuditionProgress.Note("starting kelmor-9b..."));
        TurnRecord[] turns = [Turn("W1", "fix a script", WorkOutcome.Done, 2), Turn("W1b", "amend it", WorkOutcome.Done, 3)];
        for (var i = 0; i < turns.Length; i++)
        {
            console.Started(new WorkTurn(turns[i].Id, turns[i].Label), i, 5);
            console.Ended(turns, i);
        }
        Assert.Equal(["  starting kelmor-9b...", "", "  + W1   fix a script        done  2s", "  + W1b  amend it            done  3s", ""], w.ToString().ReplaceLineEndings("\n").Split('\n'));
    }

    //the file's read moves on a timer of its own, so it has to be down before a turn's row goes up
    [Fact]
    public void A_LIVE_READ_IS_TAKEN_DOWN_BY_THE_FIRST_TURN()
    {
        //the writer locks itself at each write, the read comes from a timer's thread
        var w = new StringWriter();
        var shared = TextWriter.Synchronized(w);
        using var console = new WorkConsole(shared, rich: true, GlyphSet.Unicode, windowWidth: () => 100, ran: () => TimeSpan.FromSeconds(3));
        console.Report(AuditionProgress.Reading("kelmor-9b-Q4_K_M.gguf"));
        Fakes.Waits.Until(() => { lock (shared) return w.ToString().Contains("reading kelmor", StringComparison.Ordinal); }, () => "no read was drawn");
        console.Started(new WorkTurn("W1", "fix a script"), 0, 5);
        Assert.Equal("  (1 of 5) fix a script\u2026 3s", Last(w).TrimStart('\n'));
    }

    //what a server sent back is a stranger's text
    [Fact]
    public void A_FAILED_ROW_IS_ONE_ROW_WITH_NO_ESCAPE_IN_IT()
    {
        var w = new StringWriter();
        using var console = new WorkConsole(w, rich: false, GlyphSet.Ascii);
        console.Ended([Turn("W4", "use a service", WorkOutcome.Failed, 8) with { Line = "HTTP 500 \u001b[2J\r\nno slot" }], 0);
        var row = Assert.Single(w.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("  x W4   use a service       failed: HTTP 500", row, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', row);
        Assert.EndsWith("no slot  8s", row, StringComparison.Ordinal);
    }
}
