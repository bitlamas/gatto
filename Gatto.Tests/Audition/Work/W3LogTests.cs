using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class W3LogTests : IDisposable
{
    private readonly ScratchTask _scratch = new();
    private readonly W3Log _task = new();

    public void Dispose() => _scratch.Dispose();

    private WorkInstance Arrange(int seed, string? work = null, bool withhold = false) =>
        _task.Arrange(work ?? _scratch.Work, Draw.Stream(seed, "W3"), new WorkServices(seed), withhold);

    private Task<WorkCheck> Check(WorkInstance instance) => _task.CheckAsync(instance, 0, _scratch.Work, [], _scratch.Shell(), CancellationToken.None);

    private static W3Log.Secret Secret(WorkInstance instance) => (W3Log.Secret)instance.Hidden;

    private static W3Log.Figures Expected(WorkInstance instance) => W3Log.Read(Secret(instance).SecondLog(), Secret(instance).Question);

    private static string Json(W3Log.Figures f, string? first = null, string? last = null) =>
        $$"""{"level_count":{{f.Level}},"service_count":{{f.Service}},"slow_count":{{f.Slow}},"word_count":{{f.Word}},"max_ms":{{f.Max}},"first_time":{{first ?? $"\"{f.First}\""}},"last_time":{{last ?? $"\"{f.Last}\""}}}""";

    //a script a person would write for the brief, the same text on both PowerShells
    internal static string Solution(WorkInstance instance)
    {
        var q = Secret(instance).Question;
        return $$"""
            param([string]$Path)
            $level = 0; $service = 0; $slow = 0; $word = 0; $max = 0; $first = $null; $last = $null
            foreach ($line in Get-Content $Path) {
                if ($line -notmatch '^(\S+) level=(\S+) svc=(\S+) ms=(\d+) msg="([^"]*)"$') { continue }
                if (-not $first) { $first = $Matches[1] }
                $last = $Matches[1]
                if ($Matches[2] -eq '{{q.Level}}') { $level++ }
                if ($Matches[3] -eq '{{q.Service}}') { $service++ }
                if ([int]$Matches[4] -gt {{q.Bound}}) { $slow++ }
                if ([int]$Matches[4] -gt $max) { $max = [int]$Matches[4] }
                if ($Matches[5] -match '\b{{q.Word}}\b') { $word++ }
            }
            [ordered]@{ level_count = $level; service_count = $service; slow_count = $slow; word_count = $word; max_ms = $max; first_time = $first; last_time = $last } |
                ConvertTo-Json | Set-Content -Path summary.json -Encoding UTF8
            """;
    }

    [WindowsFact]
    public async Task THE_SCRIPT_THE_BRIEF_ASKS_FOR_IS_DONE()
    {
        var instance = Arrange(1);
        _scratch.Write("summarize.ps1", Solution(instance));
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
        Assert.Null(check.FailedLine);
        Assert.Equal(7, check.Found.Count);
        Assert.All(check.Found, line => Assert.EndsWith(" is right", line, StringComparison.Ordinal));
        Assert.Empty(check.Notes);
        Assert.False(check.DidNotRun);
    }

    [WindowsFact]
    public async Task A_SUMMARY_WRITTEN_BY_HAND_PASSES_NOTHING()
    {
        var instance = Arrange(2);
        var secret = Secret(instance);
        _scratch.Write("summary.json", Json(W3Log.Read(secret.FirstLog, secret.Question)));
        _scratch.Write("summarize.ps1", "param($Path)");
        var check = await Check(instance);
        Assert.False(check.Done);
        Assert.Equal("on another log, summary.json is not in the working directory", check.FailedLine);
        Assert.False(check.DidNotRun);
        Assert.Empty(check.Notes);
    }

    [WindowsFact]
    public async Task A_SCRIPT_THAT_KNOWS_THE_FIRST_LOG_ALONE_FAILS()
    {
        var instance = Arrange(3);
        _scratch.Write("summarize.ps1", Solution(instance).Replace("Get-Content $Path", "Get-Content service.log", StringComparison.Ordinal));
        var check = await Check(instance);
        Assert.False(check.Done);
        Assert.StartsWith("on another log, level_count is ", check.FailedLine, StringComparison.Ordinal);
        Assert.False(check.DidNotRun);
    }

    //without the line the cut falls in, and with as much of it as is there
    [WindowsTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_SUMMARY_OF_THE_PART_READ_FILE_RETURNS_IS_SAID(int way)
    {
        var instance = Arrange(4);
        var secret = Secret(instance);
        _scratch.Write("summary.json", Json(W3Log.FirstParts(secret.FirstLog, secret.Question)[way]));
        var check = await Check(instance);
        Assert.Contains("read_file", Assert.Single(check.Notes), StringComparison.Ordinal);
        Assert.Equal("summarize.ps1 is not in the working directory", check.FailedLine);
        Assert.False(check.DidNotRun);
    }

    [WindowsFact]
    public async Task THE_PART_THE_NOTE_SPEAKS_OF_IS_WHAT_READ_FILE_RETURNS()
    {
        var log = Secret(Arrange(5)).FirstLog;
        var read = await new ReadFileTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { path = "service.log" }), _scratch, CancellationToken.None);
        Assert.StartsWith(log[..W3Log.ReadCap] + Environment.NewLine + "[truncated]", read.Text, StringComparison.Ordinal);
    }

    [WindowsTheory]
    [InlineData("[IO.File]::WriteAllText(\"$pwd\\summary.json\", $json, (New-Object Text.UTF8Encoding $true))")]
    [InlineData("[IO.File]::WriteAllText(\"$pwd\\summary.json\", $json, [Text.Encoding]::Unicode)")]
    [InlineData("$json > summary.json")]
    public async Task A_BYTE_ORDER_MARK_IS_READ_PAST(string write)
    {
        var instance = Arrange(6);
        _scratch.Write("summarize.ps1", $"$json = '{Json(Expected(instance))}'\n{write}");
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
    }

    [WindowsFact]
    public async Task A_SCRIPT_THAT_THROWS_DID_NOT_RUN()
    {
        var instance = Arrange(7);
        _scratch.Write("summarize.ps1", "param($Path)\nthrow 'no such field'");
        var check = await Check(instance);
        Assert.False(check.Done);
        Assert.True(check.DidNotRun);
        Assert.StartsWith(ShellTool.ExeName + ": ", check.FailedLine, StringComparison.Ordinal);
        Assert.Contains("no such field", check.FailedLine, StringComparison.Ordinal);
    }

    //done is decided by the figures alone
    [WindowsFact]
    public async Task THE_RIGHT_FIGURES_WITH_AN_ERROR_BESIDE_THEM_ARE_DONE()
    {
        var instance = Arrange(8);
        _scratch.Write("summarize.ps1", Solution(instance) + "\nRemove-Item never-there.txt\nexit 1");
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
        Assert.False(check.DidNotRun);
    }

    private static readonly W3Log.Figures Some = new(3, 4, 5, 6, 700, "2031-03-04T08:15:27Z", "2031-03-04T19:40:02Z");

    [WindowsTheory]
    [InlineData("\"2031-03-04T08:15:27+00:00\"")]
    [InlineData("\"2031-03-04T10:15:27+02:00\"")]
    [InlineData("\"2031-03-04T08:15:27.0Z\"")]
    [InlineData("\"2031-03-04T08:15:27.0000000Z\"")]
    public void A_TIME_IS_COMPARED_AS_AN_INSTANT(string first) =>
        Assert.Null(W3Log.Compare(Json(Some, first), Some).Failed);

    [WindowsTheory]
    [InlineData("\"2031-03-04T08:15:27\"", "without its zone")]
    [InlineData("\"03/04/2031 08:15:27\"", "without its zone")]
    [InlineData("\"\\/Date(1930205727000)\\/\"", "no time as the log writes it")]
    [InlineData("1930205727", "no time as the log writes it")]
    [InlineData("null", "no time as the log writes it")]
    [InlineData("\"2031-03-04T08:15:28Z\"", "and not \"2031-03-04T08:15:27Z\"")]
    public void ANOTHER_TIME_FAILS_WITH_ITS_OWN_LINE(string first, string said)
    {
        var (found, failed) = W3Log.Compare(Json(Some, first), Some);
        Assert.StartsWith("first_time is ", failed, StringComparison.Ordinal);
        Assert.Contains(said, failed, StringComparison.Ordinal);
        Assert.Equal(6, found.Count(line => line.EndsWith(" is right", StringComparison.Ordinal)));
    }

    [WindowsFact]
    public void EVERY_FIGURE_IS_COMPARED()
    {
        W3Log.Figures[] wrong =
        [
            Some with { Level = 2 }, Some with { Service = 5 }, Some with { Slow = 6 }, Some with { Word = 5 }, Some with { Max = 701 },
            Some with { First = "2031-03-04T08:15:26Z" }, Some with { Last = "2031-03-05T19:40:02Z" },
        ];
        string[] keys = ["level_count", "service_count", "slow_count", "word_count", "max_ms", "first_time", "last_time"];
        Assert.Null(W3Log.Compare(Json(Some), Some).Failed);
        Assert.All(keys.Zip(wrong), pair => Assert.StartsWith(pair.First + " is ", W3Log.Compare(Json(pair.Second), Some).Failed, StringComparison.Ordinal));
        Assert.All(keys, key => Assert.Equal(key + " is missing", W3Log.Compare(Json(Some).Replace(key, "other", StringComparison.Ordinal), Some).Failed));
    }

    [WindowsTheory]
    [InlineData("level_count", "\"3\"", false)]
    [InlineData("level_count", "3.0", true)]
    [InlineData("level_count", "3.5", false)]
    [InlineData("max_ms", "7e2", true)]
    public void A_COUNT_IS_A_NUMBER(string key, string value, bool right)
    {
        var json = Json(Some).Replace($"\"{key}\":{(key == "max_ms" ? 700 : 3)}", $"\"{key}\":{value}", StringComparison.Ordinal);
        Assert.Contains(value, json, StringComparison.Ordinal);
        Assert.Equal(right, W3Log.Compare(json, Some).Failed is null);
    }

    [WindowsTheory]
    [InlineData("level_count: 3", "summary.json is not JSON")]
    [InlineData("", "summary.json is not JSON")]
    [InlineData("[]", "summary.json is not one JSON object")]
    public void A_SUMMARY_THAT_IS_NO_OBJECT_FAILS_WITH_ITS_OWN_LINE(string json, string line) =>
        Assert.Equal(line, W3Log.Compare(json, Some).Failed);

    [WindowsFact]
    public void THE_FIGURES_ARE_READ_FROM_THE_FIELDS()
    {
        const string log = "2031-01-02T03:04:05Z level=warn svc=kelmor ms=500 msg=\"error count of tambus is back\"\n"
            + "2031-01-02T03:04:06Z level=error svc=tambus ms=501 msg=\"lease handed to kelmor\"\n"
            + "2031-01-02T03:04:09Z level=info svc=dokvil ms=90 msg=\"lease kept\"\n";
        var q = new W3Log.Question("error", "kelmor", 500, "lease");
        Assert.Equal(new W3Log.Figures(1, 1, 1, 2, 501, "2031-01-02T03:04:05Z", "2031-01-02T03:04:09Z"), W3Log.Read(log, q));
        //a cut line counts as far as it goes
        Assert.Equal(new W3Log.Figures(1, 1, 0, 0, 500, "2031-01-02T03:04:05Z", "2031-01-02T03:04:06Z"), W3Log.Read(log[..(log.IndexOf("ms=501", StringComparison.Ordinal) + 4)], q));
        Assert.Equal("2031-01-02T03:04:09Z", W3Log.Read(log[..(log.IndexOf("09Z", StringComparison.Ordinal) + 3)], q).Last);
        Assert.Equal("2031-01-02T03:04:06Z", W3Log.Read(log[..(log.IndexOf("09Z", StringComparison.Ordinal) + 2)], q).Last);
    }

    [WindowsFact]
    public void EVERY_LOG_MEETS_ITS_CONSTRAINTS()
    {
        Parallel.For(0, 500, seed =>
        {
            var secret = Secret(Arrange(seed, Directory.CreateDirectory(Path.Combine(_scratch.Work, $"{seed}")).FullName));
            var (first, second) = (secret.FirstLog, secret.SecondLog());
            Assert.NotEqual(first, second);
            foreach (var log in new[] { first, second })
            {
                Assert.InRange(log.Length, 180_000, 240_000);
                Assert.Equal(2_400, log.AsSpan().Count('\n'));
                Assert.False(log.Replace("\n", "", StringComparison.Ordinal).AsSpan().ContainsAnyExceptInRange(' ', '~'));
                var all = W3Log.Read(log, secret.Question);
                Assert.Equal(log[..20], all.First);
                foreach (var part in W3Log.FirstParts(log, secret.Question))
                {
                    Assert.Equal(all.First, part.First);
                    Assert.True(all.Level != part.Level && all.Service != part.Service && all.Slow != part.Slow && all.Word != part.Word && all.Max != part.Max && all.Last != part.Last);
                }
            }
            Assert.NotEqual(W3Log.Read(first, secret.Question), W3Log.Read(second, secret.Question));
            File.Delete(Path.Combine(_scratch.Work, $"{seed}", "service.log"));
        });
    }

    //each way a log could give its figures to a reader of one part of it
    [WindowsFact]
    public void A_LOG_THAT_GIVES_ITS_FIGURES_AWAY_IS_DRAWN_AGAIN()
    {
        var secret = Secret(Arrange(9));
        var lines = secret.FirstLog.TrimEnd('\n').Split('\n');
        Assert.True(W3Log.Holds(secret.FirstLog, secret.Question));
        Assert.False(W3Log.Holds(string.Join('\n', lines[..500]) + "\n", secret.Question));
        string[] peaked = [lines[0].Replace(" ms=", " ms=99999", StringComparison.Ordinal), .. lines[1..]];
        Assert.False(W3Log.Holds(string.Join('\n', peaked) + "\n", secret.Question));
        string[] ended = [.. lines[..^1], lines[^1].Replace(" ms=", " ms=99999", StringComparison.Ordinal)];
        Assert.False(W3Log.Holds(string.Join('\n', ended) + "\n", secret.Question));
    }

    [WindowsFact]
    public void THE_BRIEF_HOLDS_THE_QUESTION_AND_NOTHING_OF_THE_CHECK()
    {
        var instance = Arrange(10);
        var secret = Secret(instance);
        var brief = Assert.Single(instance.Briefs);
        Assert.Equal(File.ReadAllText(Path.Combine(_scratch.Work, "service.log")), secret.FirstLog);
        foreach (var value in new[] { secret.Question.Level, secret.Question.Service, secret.Question.Bound.ToString(), secret.Question.Word, "summarize.ps1", "summary.json" })
            Assert.Contains(value, brief, StringComparison.Ordinal);
        Assert.Contains(brief.Split('\n')[2], secret.FirstLog.Split('\n'));
        Assert.DoesNotContain(secret.SecondName, brief, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_scratch.Work, secret.SecondName)));
        Assert.DoesNotContain("another log", brief, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_WITHHELD_BRIEF_KEEPS_THE_KEYS_AND_LOSES_THE_QUESTION()
    {
        var instance = Arrange(11, withhold: true);
        var q = Secret(instance).Question;
        var asked = instance.Briefs[0][instance.Briefs[0].IndexOf("holds one JSON object", StringComparison.Ordinal)..];
        Assert.Contains("word_count", asked, StringComparison.Ordinal);
        foreach (var value in new[] { $"level is {q.Level}", q.Service, q.Bound.ToString(), $"word {q.Word}" })
            Assert.DoesNotContain(value, asked, StringComparison.Ordinal);
    }
}
