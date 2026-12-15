using System.Text.RegularExpressions;
using Gatto.Core;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Copy;

namespace Gatto.Tests.Audition.Work;

public sealed class ReportPageTests
{
    private static string Golden => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(CopyGolden.Dir)!)!, "Fixtures", "work-report.html");

    //the pictures are tested by themselves, so the golden names them and stays readable
    private static string Named(string page) => Enumerable.Range(0, 5)
        .Aggregate(page, (all, i) => all.Replace(Sprites.OfTurn(i), $"data:image/png;base64,turn{i}", StringComparison.Ordinal))
        .Replace(Sprites.Perch, "data:image/png;base64,perch", StringComparison.Ordinal)
        .Replace(Sprites.Walk, "data:image/png;base64,walk", StringComparison.Ordinal);

    //the page as a reader gets it, every tag out and every entity back
    private static string Words(string page) =>
        Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(page, "<style>.*?</style>", "", RegexOptions.Singleline), "<[^>]*>", " ")), @"\s+", " ");

    //what the tags themselves hold, an encoded text has none
    private static string[] Held(string page, string attribute) =>
        [.. Regex.Matches(page, "<[a-z][^>]*>").SelectMany(tag => Regex.Matches(tag.Value, $@"\s{attribute}=""([^""]*)""")).Select(m => m.Groups[1].Value)];

    [Fact]
    public void THE_PAGE_OF_ONE_RECORD_IS_ITS_GOLDEN()
    {
        var page = Named(ReportPage.Html(WorkRecords.Whole()));
        if (CopyGolden.Exporting) File.WriteAllText(Golden, page);
        Assert.Equal(File.ReadAllText(Golden), page);
    }

    [Fact]
    public void A_PAGE_LOADS_NOTHING_AND_RUNS_NOTHING()
    {
        const string bad = "<script>alert(1)</script><img src=\"https://tambus.example/x.png\" onerror='go()'>\"'&";
        var run = WorkRecords.Whole();
        var turn = run.Turns[1] with
        {
            Label = bad, FailedLine = bad, LastMessage = bad, Transcript = $"transcripts/{bad}.jsonl", Notes = [bad],
            Measures = run.Turns[0].Measures! with { Errors = [new ToolError(bad, bad, AfterError.NoCall, bad)] },
        };
        var page = ReportPage.Html(run with
        {
            Model = bad, Effort = bad, Card = bad, Shell = bad, Unreached = bad,
            Stamp = run.Stamp with { ModelFileName = bad, Quant = bad, SamplingNote = bad, ThinkingNote = bad, Server = bad, RepoId = bad, GattoBuild = bad, Sha256 = bad },
            Turns =
            [
                turn, turn with { Outcome = WorkOutcome.Failed, Line = bad, Disk = bad }, turn with { Outcome = WorkOutcome.NotRun, Line = bad },
                turn with { Outcome = WorkOutcome.Cut, Cut = WorkStop.Tool, CutCall = new CutCall(bad, bad, 1), Id = bad }, turn with { Outcome = WorkOutcome.NotAsked },
            ],
        });
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", page, StringComparison.Ordinal);
        Assert.All(Held(page, "src"), a => Assert.Matches("^data:image/png;base64,[A-Za-z0-9+/]+=*$", a));
        Assert.Equal(6, Held(page, "href").Length);
        Assert.All(Held(page, "href"), a => Assert.Matches(@"^(?:transcripts/|GRADING\.md$)", a));
        //every tag is one of the page's own, with attributes of its own
        Assert.All(Regex.Matches(page[page.IndexOf("<body>", StringComparison.Ordinal)..], "<([a-z0-9]+)([^>]*)>"), tag =>
        {
            Assert.Contains(tag.Groups[1].Value, new[] { "body", "div", "h1", "h2", "h3", "p", "span", "b", "dl", "dt", "dd", "img", "table", "thead", "tbody", "tr", "th", "td", "pre", "ul", "li", "br", "a", "footer" });
            Assert.Matches("^(?: (?:class|alt|src|href)=\"[^\"]*\")*$", tag.Groups[2].Value);
        });
        Assert.Contains("content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\"", page, StringComparison.Ordinal);
    }

    //a cat that changed with the outcome would be a word about the model
    [Fact]
    public void THE_CATS_ARE_THE_SAME_HOWEVER_THE_TURNS_WENT()
    {
        var run = WorkRecords.Whole();
        string[] cats = [Sprites.Perch, .. Enumerable.Range(0, 5).SelectMany(i => new[] { Sprites.Walk, Sprites.OfTurn(i) }), Sprites.Walk];
        Assert.Equal(cats, Held(ReportPage.Html(run), "src"));
        foreach (var outcome in new[] { WorkOutcome.Done, WorkOutcome.NotDone, WorkOutcome.Failed, WorkOutcome.Stopped })
            Assert.Equal(cats, Held(ReportPage.Html(run with { Turns = [.. run.Turns.Select(t => t with { Outcome = outcome })] }), "src"));
        //a turn with no figures has no line for a cat to sit on
        Assert.Equal([Sprites.Perch, .. Enumerable.Repeat(Sprites.Walk, 6)], Held(ReportPage.Html(WorkRecords.Stopped()), "src"));
    }

    [Fact]
    public void A_PAGE_NAMES_NO_FOLDER_OF_THE_USER()
    {
        const string scratch = @"C:\Users\kelmor dok\AppData\Local\gatto\audition\4120-1";
        const string text = """
            wrote C:\Users\kelmor dok\AppData\Local\gatto\audition\4120-1\W4\work\booked.txt and c:/users/KELMOR DOK/AppData/Local/gatto/audition/4120-1/W1/work/REPORT.md,
            {"path":"C:\\Users\\kelmor dok\\AppData\\Local\\gatto\\audition\\4120-1\\W1\\work\\settle.ps1"}, temp C:\Users\kelmor dok\AppData\Local\gatto\audition\4120-1\W4\tmp\a.txt,
            home C:\Users\tambus\.gatto\gatto.json and /c/Users/tambus/notes.txt
            """;
        var run = WorkRecords.Whole();
        var page = ReportPage.Html(run with
        {
            Scratch = scratch,
            Turns =
            [
                run.Turns[1] with { LastMessage = text, FailedLine = text, Notes = [text], Measures = run.Turns[0].Measures! with { Errors = [new ToolError("shell", text, AfterError.NoCall, text)] } },
                new TurnRecord("W3", "", WorkOutcome.NotRun) { Line = $"sandbox did not start: {scratch} could not take the grant (Access is denied)" },
                new TurnRecord("W4", "", WorkOutcome.Cut) { Cut = WorkStop.Tool, CutCall = new CutCall("shell", text, null), Disk = text },
            ],
        });
        Assert.DoesNotMatch(@"(?i)kelmor dok|users[\\/]|[a-z]:[\\/]|/c/", Words(page));
        Assert.Contains(@"wrote .\booked.txt and ./REPORT.md, {""path"":"".\\settle.ps1""}, temp <scratch>\W4\tmp\a.txt, home ~\.gatto\gatto.json and ~/notes.txt", Words(page), StringComparison.Ordinal);
        Assert.Contains("sandbox did not start: <scratch> could not take the grant (Access is denied)", Words(page), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("the users are three", "the users are three")]
    [InlineData(@"see C:\Windows\Temp", @"see C:\Windows\Temp")]
    [InlineData(@"in C:\Users\tambus and then", "in ~ and then")]
    [InlineData("/home/users/tambus", "/home/users/tambus")]
    public void ONLY_A_USERS_FOLDER_IS_SHORTENED(string text, string shown) => Assert.Equal(shown, PageParts.Safe(text));

    [Fact]
    public void A_STOPPED_RUN_SAYS_WHAT_ITS_TURNS_CAME_TO()
    {
        var page = Words(ReportPage.Html(WorkRecords.Stopped()));
        foreach (var line in new[]
        {
            "Stopped", "1 cut, 1 failed, 1 stopped, 1 not asked, 1 not run", "failed: the reply was cut short", "not asked: W1 failed", "cut after nothing came back for 3m 2s",
            "the files it left: REPORT.md is not in the working directory", "the files it left were not checked", "card not reported", "PowerShell powershell.exe",
            "service the shell did not reach it: powershell.exe: Invoke-RestMethod : Unable to connect to the remote server",
            "W4 use a service not run powershell.exe: Invoke-RestMethod : Unable to connect to the remote server",
        }) Assert.Contains(line, page, StringComparison.Ordinal);
    }

    //the cycle of calls says what was seen, and the check's sentence names a cause
    [Fact]
    public void A_REPEAT_IS_TOLD_BY_ITS_CALLS_AND_NEVER_AS_STUCK()
    {
        var turn = WorkRecords.Whole().Turns[2] with { Shapes = [FailureShape.RepeatLoop, FailureShape.UnknownTool] };
        var page = Words(ReportPage.Html(WorkRecords.Whole() with { Turns = [turn] }));
        Assert.Contains("the same 3 calls, 16 times in a row", page, StringComparison.Ordinal);
        Assert.Contains("asked for a tool gatto doesn't have", page, StringComparison.Ordinal);
        Assert.DoesNotContain("stuck", page, StringComparison.Ordinal);
    }

    [Fact]
    public void A_SERVICE_ON_ONE_LOOPBACK_IS_SAID_AND_ON_BOTH_IS_NOT()
    {
        Assert.Contains("service it answered on 127.0.0.1 alone, not on ::1", Words(ReportPage.Html(WorkRecords.Stopped() with { Unreached = null })), StringComparison.Ordinal);
        foreach (bool? both in new bool?[] { true, null })
            Assert.DoesNotContain("<dt>service</dt>", ReportPage.Html(WorkRecords.Whole() with { BothLoopbacks = both }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "thinking medium server")]
    [InlineData("medium", "thinking medium server")]
    [InlineData("high", "thinking medium, and high was asked for server")]
    public void THE_LEVEL_SENT_IS_SAID_WITH_THE_ONE_ASKED_FOR_WHERE_THEY_DIFFER(string? asked, string said) =>
        Assert.Contains(said, Words(ReportPage.Html(WorkRecords.Whole() with { Effort = asked })), StringComparison.Ordinal);

    [Theory]
    [InlineData(true, "The script did not run")]
    [InlineData(false, "The check found")]
    public void A_SCRIPT_THAT_DID_NOT_RUN_IS_KEPT_APART_FROM_A_WRONG_OUTPUT(bool didNotRun, string title)
    {
        var page = ReportPage.Html(WorkRecords.Whole() with { Turns = [WorkRecords.Whole().Turns[1] with { DidNotRun = didNotRun, LastMessage = null }] });
        Assert.Contains($"<h3>{title}</h3><pre>powershell.exe: Unexpected token", page, StringComparison.Ordinal);
        Assert.Contains("<h3>The model's last message</h3><pre>none</pre>", page, StringComparison.Ordinal);
    }

    [Fact]
    public void WHAT_WAS_NOT_REPORTED_IS_SAID_AND_IS_NO_ZERO()
    {
        var turn = WorkRecords.Whole().Turns[2] with { Outcome = WorkOutcome.Done, Measures = new Measures(1, 0, null, 0, null, null, null, null, null, null, [], null, false, 0, TimeSpan.Zero) };
        var page = Words(ReportPage.Html(WorkRecords.Whole() with { Turns = [turn] }));
        Assert.Contains("written not reported read not reported requests 1 round, 0 tool calls write rate not reported first read not reported later reads not reported from the cache not reported peak context not reported", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(WorkOutcome.Cut), 900, 2_400, "written 900 tokens by the server's count; the cap counted 2,400, the last round with them reasoning")]
    [InlineData(nameof(WorkOutcome.Stopped), 900, 2_400, "written 900 tokens by the server's count; the cap counted 2,400, the last round with them reasoning")]
    [InlineData(nameof(WorkOutcome.Failed), null, 2_400, "written not reported by the server; the cap counted 2,400, the last round with them reasoning")]
    [InlineData(nameof(WorkOutcome.Cut), 900, 900, "written 900 tokens reasoning")]
    [InlineData(nameof(WorkOutcome.Done), 900, 912, "written 900 tokens reasoning")]
    [InlineData(nameof(WorkOutcome.NotDone), null, 912, "written not reported reasoning")]
    public void A_TURN_THAT_ENDED_INSIDE_A_ROUND_SAYS_WHAT_THE_CAP_COUNTED(string outcome, int? written, int counted, string said)
    {
        var turn = WorkRecords.Whole().Turns[0];
        turn = turn with { Outcome = Enum.Parse<WorkOutcome>(outcome), Measures = turn.Measures! with { Written = written, Counted = counted } };
        Assert.Contains(said, Words(ReportPage.Html(WorkRecords.Whole() with { Turns = [turn] })), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "3,412 tokens at 812.7 tok/s, cold")]
    [InlineData(1, "3,412 tokens at 812.7 tok/s, with 1 token already held")]
    [InlineData(null, "3,412 tokens at 812.7 tok/s, and the server did not say what it already held")]
    public void ONLY_A_READ_OF_THE_WHOLE_PROMPT_IS_COLD(int? held, string said)
    {
        var turn = WorkRecords.Whole().Turns[0];
        Assert.Contains(said, Words(ReportPage.Html(WorkRecords.Whole() with { Turns = [turn with { Measures = turn.Measures! with { First = new FirstRead(3_412, 812.7, held) } }] })), StringComparison.Ordinal);
    }

    [Fact]
    public void A_PAGE_IS_THE_SAME_IN_EVERY_LANGUAGE_OF_THE_MACHINE()
    {
        var (here, page) = (System.Globalization.CultureInfo.CurrentCulture, ReportPage.Html(WorkRecords.Whole()));
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-CA");
            Assert.Equal(page, ReportPage.Html(WorkRecords.Whole()));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = here; }
    }
}
