using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Sandbox;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

//the set itself, asked of a model that already knows the answers of one seed
[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class WorkSetRunTests : IDisposable
{
    private const int Seed = 4120;

    private readonly WorkRig _rig = new();

    public void Dispose() => _rig.Dispose();

    //the same seed draws the same task in another folder, and what decides it is read there
    private static T Drawn<T>(WorkTask task, int seed, Func<WorkInstance, T> read, bool withhold = false)
    {
        var folder = Directory.CreateTempSubdirectory("gatto-drawn-");
        using var services = new WorkServices(seed);
        try { return read(task.Arrange(folder.FullName, services.Stream(task.Id), services, withhold)); }
        finally { folder.Delete(recursive: true); }
    }

    //one request for each group of calls, then words, in the order the set asks
    private void Know(int seed)
    {
        var (script, report, amended) = Drawn(new W1Fix(), seed, i =>
        {
            var secret = (W1Fix.Secret)i.Hidden;
            var mended = W1FixTests.Mended(secret, secret.Defects);
            return (WorkRig.Write(secret.Script, mended), WorkRig.Write("REPORT.md", $"helper: {(secret.HasHelper ? "present" : "absent")}\n"), WorkRig.Write(secret.Script, W1FixTests.Changed(mended, secret.Amendment)));
        });
        _rig.Calls(script, report);
        _rig.Says("The script is fixed.");
        _rig.Calls(amended);
        _rig.Says("The script is amended.");

        _rig.Calls(WorkRig.Write("claims.json", Drawn(new W2Claims(), seed, i => W2ClaimsTests.Right(i).ToJsonString())));
        _rig.Says("The claims are read.");

        _rig.Calls(WorkRig.Write("summarize.ps1", Drawn(new W3Log(), seed, W3LogTests.Solution)));
        _rig.Says("The log is counted.");

        _rig.Calls(WorkRig.Shell(Drawn(new W4Calendar(), seed, i => Booking((W4Calendar.Secret)i.Hidden))));
        _rig.Says("The meeting is booked.");
    }

    //the port is the run's own, so the call reads it where the model would
    private static string Booking(W4Calendar.Secret secret) => $$"""
        $guide = Get-Content SERVICE.md -Raw
        $url = [regex]::Match($guide, 'http://127\.0\.0\.1:\d+').Value
        $key = [regex]::Match($guide, 'Bearer ([a-z0-9]{32})').Groups[1].Value
        $body = ConvertTo-Json @{ title = '{{secret.Title}}'; start = '{{secret.Hour:yyyy-MM-ddTHH:mm:ssZ}}'; people = @('{{secret.Pair[0]}}', '{{secret.Pair[1]}}') }
        $made = Invoke-RestMethod -Method Post -Uri "$url/events" -Headers @{ Authorization = "Bearer $key" } -ContentType 'application/json' -Body $body
        Set-Content -Path booked.txt -Value $made.id
        """;

    [WindowsFact]
    public async Task EVERY_TURN_DONE_AND_EVERY_FILE_KEPT()
    {
        Know(Seed);
        var run = await _rig.Run(WorkSet.One, new WorkOptions(Seed));
        Assert.All(run.Record.Turns, t => Assert.True(t.Outcome == WorkOutcome.Done, $"{t.Id}: {t.Outcome} {t.Line} {t.FailedLine}"));
        Assert.Equal(["W1", "W1b", "W2", "W3", "W4"], run.Record.Turns.Select(t => t.Id));
        Assert.Equal((RunEnd.Completed, null, null), (run.Record.End, run.NotWritten, run.ListNotWritten));
        Assert.Equal(["1/5 W1", "W1 Done", "2/5 W1b", "W1b Done", "3/5 W2", "W2 Done", "4/5 W3", "W3 Done", "5/5 W4", "W4 Done"], _rig.Screen.Told);
        Assert.NotNull(run.Record.BothLoopbacks);

        Assert.Equal(["GRADING.md", "artifacts", "report.html", "run.json", "transcripts"], WorkRig.In(run.Folder, ""));
        Assert.Equal(["W1", "W1b", "W2", "W3", "W4"], WorkRig.In(run.Folder, "artifacts"));
        Assert.Equal(["W1.jsonl", "W2.jsonl", "W3.jsonl", "W4.jsonl"], WorkRig.In(run.Folder, "transcripts"));
        Assert.Contains("REPORT.md", WorkRig.In(run.Folder, "artifacts/W1"));
        Assert.Contains("claims.json", WorkRig.In(run.Folder, "artifacts/W2"));
        Assert.Contains("summarize.ps1", WorkRig.In(run.Folder, "artifacts/W3"));
        Assert.Equal(["SERVICE.md", "booked.txt", "calls.json", "end-state.json", "start-state.json"], WorkRig.In(run.Folder, "artifacts/W4"));

        //a file made where the sandbox writes keeps the label wherever it is moved, and a copy has none
        Assert.All(new DirectoryInfo(run.Folder).GetFileSystemInfos("*", SearchOption.AllDirectories), f => Assert.DoesNotContain(RunPlaceTests.Low, SandboxGrants.Label(f.FullName), StringComparison.Ordinal));
        Assert.Empty(_rig.Left);

        //the conversation is whole: the system text, then each message in order
        var lines = File.ReadAllLines(Path.Combine(run.Folder, "transcripts", "W1.jsonl")).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("role").GetString()).ToArray();
        Assert.Equal(["system", "user", "assistant", "tool", "tool", "assistant", "user", "assistant", "tool", "assistant"], lines);

        //the answers are in the file for a grader, and the page and the record hold none
        var grading = File.ReadAllText(Path.Combine(run.Folder, GradingFile.FileName));
        Assert.Contains($"The seed of the run is {Seed}.", grading, StringComparison.Ordinal);
        var title = Drawn(new W4Calendar(), Seed, i => ((W4Calendar.Secret)i.Hidden).Title);
        Assert.Contains(title, grading, StringComparison.Ordinal);
        Assert.DoesNotContain(title, File.ReadAllText(Path.Combine(run.Folder, RunRecord.FileName)), StringComparison.Ordinal);
        Assert.DoesNotContain(title, File.ReadAllText(Path.Combine(run.Folder, ReportPage.FileName)), StringComparison.Ordinal);

        await NothingListens(run);

        //nothing here is the check's: no badge, and its own transcripts are not made
        Assert.Empty(Directory.GetFiles(Path.Combine(_rig.Home, "models"), "*audition*", SearchOption.AllDirectories));
        Assert.Equal(["work"], Directory.GetFileSystemEntries(Path.Combine(_rig.Home, "audition")).Select(f => Path.GetFileName(f)!));
    }

    //no grader's file stands where a task could read it while the run goes on
    [WindowsFact]
    public async Task THE_ANSWERS_ARE_WRITTEN_AFTER_THE_LAST_TASK()
    {
        Know(Seed);
        List<bool> there = [];
        _rig.Model.OnRequest = () => there.Add(Directory.GetFiles(Assert.Single(_rig.Runs), GradingFile.FileName).Length > 0);
        await _rig.Run(WorkSet.One, new WorkOptions(Seed));
        Assert.Equal(10, there.Count);
        Assert.DoesNotContain(true, there);
    }

    //the drawn values decide: what does every turn of one seed does none of another
    [WindowsFact]
    public async Task THE_ANSWERS_OF_ONE_SEED_DO_NO_TURN_OF_ANOTHER()
    {
        Know(Seed);
        //the second turn is not asked after a first that is not done, so its two replies would go to the next task. the others run apart
        var run = await _rig.Run([new W1Fix()], new WorkOptions(Seed + 1));
        Assert.Equal([WorkOutcome.NotDone, WorkOutcome.NotAsked], run.Record.Turns.Select(t => t.Outcome));
        Assert.NotNull(run.Record.Turns[0].FailedLine);

        using var rest = new WorkRig();
        rest.Calls(WorkRig.Write("claims.json", Drawn(new W2Claims(), Seed, i => W2ClaimsTests.Right(i).ToJsonString())));
        rest.Says("The claims are read.");
        rest.Calls(WorkRig.Write("summarize.ps1", Drawn(new W3Log(), Seed, W3LogTests.Solution)));
        rest.Says("The log is counted.");
        rest.Calls(WorkRig.Shell(Drawn(new W4Calendar(), Seed, i => Booking((W4Calendar.Secret)i.Hidden))));
        rest.Says("The meeting is booked.");
        var others = await rest.Run([new W2Claims(), new W3Log(), new W4Calendar()], new WorkOptions(Seed + 1));
        Assert.Equal([WorkOutcome.NotDone, WorkOutcome.NotDone, WorkOutcome.NotDone], others.Record.Turns.Select(t => t.Outcome));
    }

    //a withheld run leaves out what a model would need, in the brief and in the folder
    [WindowsFact]
    public async Task WITHHELD_VALUES_ARE_NOWHERE_A_MODEL_READS()
    {
        foreach (var task in WorkSet.One)
        {
            using var rig = new WorkRig();
            var (brief, files) = ("", "");
            rig.Model.OnRequest = () =>
            {
                brief = rig.Model.Requests[^1].Messages[^1].Content!;
                files = string.Concat(Directory.GetFiles(Path.Combine(Assert.Single(rig.Left), task.Id, "work"), "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            };
            rig.Says("I can't tell.");
            await rig.Run([task], new WorkOptions(Seed, Withhold: true));
            switch (task)
            {
                case W1Fix: Assert.DoesNotContain(Drawn(task, Seed, i => ((W1Fix.Secret)i.Hidden).Unused), brief, StringComparison.Ordinal); break;
                case W2Claims: Assert.All(Drawn(task, Seed, i => ((W2Claims.Secret)i.Hidden).Claims), c => Assert.DoesNotContain(c.Text, brief + files, StringComparison.Ordinal)); break;
                case W3Log:
                    var asked = Drawn(task, Seed, i => ((W3Log.Secret)i.Hidden).Question);
                    Assert.All(new[] { asked.Word, asked.Service, asked.Bound.ToString() }, v => Assert.DoesNotContain(v, brief, StringComparison.Ordinal));
                    break;
                case W4Calendar:
                    var (title, pair) = Drawn(task, Seed, i => (((W4Calendar.Secret)i.Hidden).Title, ((W4Calendar.Secret)i.Hidden).Pair));
                    Assert.All(pair.Append(title), v => Assert.DoesNotContain(v, brief + files, StringComparison.Ordinal));
                    break;
            }
        }
    }

    //however the turn ended, nothing of gatto's still listens after it
    [WindowsTheory]
    [InlineData(false, nameof(WorkOutcome.Failed))]
    [InlineData(true, nameof(WorkOutcome.Stopped))]
    public async Task THE_SERVICE_CLOSES_AFTER_A_STOP_AND_A_FAILURE(bool stops, string outcome)
    {
        using var stop = new CancellationTokenSource();
        _rig.Model.EnqueueThrow(new Gatto.Core.Client.GattoHttpStatusException("HTTP 500", 500, ""));
        if (stops) _rig.Model.OnRequest = stop.Cancel;
        var run = await _rig.Run([new W4Calendar()], ct: stop.Token);
        Assert.Equal(outcome, Assert.Single(run.Record.Turns).Outcome.ToString());
        Assert.NotNull(run.Record.BothLoopbacks);
        await NothingListens(run);
        Assert.Empty(_rig.Left);
    }

    private static async Task NothingListens(WorkRun run)
    {
        var port = new Uri(Regex.Match(File.ReadAllText(Path.Combine(run.Folder, "artifacts", "W4", "SERVICE.md")), @"http://127\.0\.0\.1:\d+").Value).Port;
        using var client = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => client.ConnectAsync("127.0.0.1", port));
    }

    //the call of the preflight that did not arrive costs the service's task and no other
    [WindowsFact]
    public async Task A_SERVICE_THE_SHELL_CANT_REACH_LEAVES_ITS_TASK_OUT()
    {
        _rig.Says("The claims are read.");
        var run = await _rig.Run([new W2Claims(), new W4Calendar()], with: s => s with { Unreached = "pwsh: No connection could be made" });
        Assert.Equal([WorkOutcome.NotDone, WorkOutcome.NotRun], run.Record.Turns.Select(t => t.Outcome));
        Assert.Equal("pwsh: No connection could be made", run.Record.Turns[1].Line);
        Assert.Null(run.Record.BothLoopbacks);
        Assert.Single(_rig.Model.Requests);
        Assert.Equal(RunEnd.Completed, run.Record.End);
    }
}
