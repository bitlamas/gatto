using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Sandbox;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

//what follows each way a turn can end, on tasks whose checks say what a test tells them
[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class WorkRunnerFlowTests : IDisposable
{
    private static readonly WorkLimits Wide = WorkLimits.Default;

    private readonly WorkRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static StreamEvent[] Text(int deltas, string each = "a") => [.. Enumerable.Repeat(each, deltas).Select(t => new StreamEvent.TextDelta(t))];

    //holds a turn open until its own token ends it
    private static Task Forever(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    //how each first turn ends, then: its outcome, its check, its line, the sentence on its files, the turn after it, the next task, the run
    [WindowsTheory]
    [InlineData("answer", nameof(WorkOutcome.Done), true, null, null, nameof(WorkOutcome.Done), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("tokens", nameof(WorkOutcome.Cut), true, null, "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("stall", nameof(WorkOutcome.Cut), true, null, "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("rounds", nameof(WorkOutcome.Cut), true, null, "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("tool", nameof(WorkOutcome.Cut), true, null, "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("error", nameof(WorkOutcome.Failed), true, "HTTP 500 the slot is gone", "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("short", nameof(WorkOutcome.Failed), true, "the reply was cut short", "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("length", nameof(WorkOutcome.Failed), true, "the reply was cut short", "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("length, no words", nameof(WorkOutcome.Failed), true, "the reply was cut short", "the files it left: the task's check holds", nameof(WorkOutcome.NotAsked), nameof(WorkOutcome.Done), nameof(RunEnd.Completed))]
    [InlineData("gone", nameof(WorkOutcome.Failed), true, "the server stopped", "the files it left: the task's check holds", nameof(WorkOutcome.NotRun), nameof(WorkOutcome.NotRun), nameof(RunEnd.ServerDied))]
    [InlineData("stop", nameof(WorkOutcome.Stopped), false, null, "the files it left were not checked", nameof(WorkOutcome.NotRun), nameof(WorkOutcome.NotRun), nameof(RunEnd.Stopped))]
    public async Task WHAT_FOLLOWS_EACH_END_OF_A_TURN(string how, string outcome, bool read, string? line, string? disk, string second, string next, string end)
    {
        using var stop = new CancellationTokenSource();
        var limits = Wide;
        switch (how)
        {
            case "answer": _rig.Says("It is done."); break;
            case "tokens":
                limits = Wide with { TokenCap = 12 };
                _rig.Model.EnqueueTurn(Text(40));
                break;
            case "stall":
                limits = Wide with { FirstToken = TimeSpan.FromMilliseconds(400) };
                _rig.Model.HoldNextTurn = Forever;
                _rig.Says("never read");
                break;
            case "rounds":
                limits = Wide with { Rounds = 1 };
                _rig.Calls(WorkRig.Write("a.txt", "x"));
                break;
            case "tool":
                limits = Wide with { Tool = TimeSpan.FromMilliseconds(400) };
                _rig.Calls(WorkRig.Shell("Start-Sleep -Seconds 60"));
                break;
            case "error": _rig.Model.EnqueueThrow(new GattoHttpStatusException("HTTP 500\r\nthe slot is gone", 500, "")); break;
            case "short" or "gone":
                _rig.Model.EnqueueTurn([.. Text(3), new StreamEvent.Truncated()]);
                //the process is still there at the first look, its connection is not
                var looks = 0;
                if (how == "gone") _rig.Gone = () => ++looks > 1;
                break;
            case "length": _rig.Model.EnqueueTurn([.. Text(3), new StreamEvent.Finished("length", new Usage(100, 3))]); break;
            case "length, no words": _rig.Model.EnqueueTurn(new StreamEvent.ReasoningDelta("a"), new StreamEvent.Finished("length", new Usage(100, 1))); break;
            case "stop":
                _rig.Model.HoldNextTurn = ct => { stop.Cancel(); return Forever(ct); };
                _rig.Says("never read");
                break;
        }
        var (first, other) = (new StubTask("A1", turns: 2), new StubTask("A2"));
        if (second == nameof(WorkOutcome.Done)) _rig.Says("The second is done.");
        if (next == nameof(WorkOutcome.Done)) _rig.Says("The other is done.");
        var run = await _rig.Run([first, other], new WorkOptions(Limits: limits), ct: stop.Token);

        var turns = run.Record.Turns;
        Assert.Equal([outcome, second, next], turns.Select(t => t.Outcome.ToString()));
        Assert.Equal((line, disk), (turns[0].Line, turns[0].Disk));
        Assert.Equal((read ? 1 : 0) + (second == nameof(WorkOutcome.Done) ? 1 : 0), first.Checks.Count);
        Assert.Equal(next == nameof(WorkOutcome.Done) ? 1 : 0, other.Checks.Count);
        Assert.Equal(end, run.Record.End.ToString());
        Assert.Equal(outcome == nameof(WorkOutcome.Cut) ? how : null, turns[0].Cut?.ToString().ToLowerInvariant());
        Assert.Equal(how is "stall" or "tool", turns[0].Waited is not null);
        Assert.Equal(how == "tool" ? new CutCall("shell", "Start-Sleep -Seconds 60", null) : null, turns[0].CutCall);

        //every file of the run is there however it ended, the working directory of each turn that ran with them
        Assert.Null(run.NotWritten);
        Assert.Null(run.ListNotWritten);
        Assert.All(new[] { RunRecord.FileName, ReportPage.FileName, GradingFile.FileName }, name => Assert.True(File.Exists(Path.Combine(run.Folder, name)), name));
        Assert.Equal(turns.Where(t => t.Measures is not null).Select(t => t.Id), WorkRig.In(run.Folder, "artifacts"));
        Assert.Empty(_rig.Left);
    }

    [WindowsFact]
    public async Task A_CUT_TURN_WHOSE_FILES_ARE_WRONG_SAYS_WHAT_THE_CHECK_FOUND()
    {
        _rig.Model.EnqueueTurn(Text(40));
        var run = await _rig.Run([new StubTask("A1", check: (_, _) => StubTask.Fails("a.txt is not there", didNotRun: true))], new WorkOptions(Limits: Wide with { TokenCap = 12 }));
        var turn = Assert.Single(run.Record.Turns);
        Assert.Equal((WorkOutcome.Cut, "the files it left: a.txt is not there"), (turn.Outcome, turn.Disk));
        Assert.Equal((null, false), (turn.FailedLine, turn.DidNotRun));
        //the words were cut in flight, and the mark the loop puts after them is not the model's
        Assert.Equal("aaaaaaaaaaaa", turn.LastMessage![..12]);
        Assert.DoesNotContain("truncated", turn.LastMessage, StringComparison.Ordinal);
    }

    //both are over at once, and what the user did is what happened
    [WindowsFact]
    public async Task A_STOP_IN_A_TURN_THE_WATCHDOG_ALSO_CUTS_IS_A_STOP()
    {
        using var stop = new CancellationTokenSource();
        var task = new StubTask("A1");
        _rig.Model.EnqueueTurn(Text(40));
        _rig.Model.HoldAfterFirstEvent = _ => { stop.Cancel(); return Task.CompletedTask; };
        var run = await _rig.Run([task, new StubTask("A2")], new WorkOptions(Limits: Wide with { TokenCap = 0 }), ct: stop.Token);
        Assert.Equal([WorkOutcome.Stopped, WorkOutcome.NotRun], run.Record.Turns.Select(t => t.Outcome));
        Assert.Null(run.Record.Turns[0].Cut);
        Assert.Empty(task.Checks);
    }

    //the answer stood when the user pressed the key, but the check had not read the files
    [WindowsFact]
    public async Task A_STOP_WHILE_THE_CHECK_READS_LEAVES_THE_TURN_UNCHECKED()
    {
        using var stop = new CancellationTokenSource();
        _rig.Says("It is done.");
        var run = await _rig.Run([new StubTask("A1", turns: 2, check: (_, _) => { stop.Cancel(); throw new OperationCanceledException(); })], ct: stop.Token);
        Assert.Equal([WorkOutcome.Stopped, WorkOutcome.NotRun], run.Record.Turns.Select(t => t.Outcome));
        Assert.Equal("the files it left were not checked", run.Record.Turns[0].Disk);
        Assert.Equal(RunEnd.Stopped, run.Record.End);
    }

    [WindowsFact]
    public async Task NO_CHECK_READS_THE_FILES_OF_A_STOPPED_TURN()
    {
        using var stop = new CancellationTokenSource();
        _rig.Model.HoldNextTurn = ct => { stop.Cancel(); return Forever(ct); };
        _rig.Says("never read");
        var task = new StubTask("A1") { Heedless = true };
        var turn = Assert.Single((await _rig.Run([task], ct: stop.Token)).Record.Turns);
        Assert.Empty(task.Checks);
        Assert.Equal((WorkOutcome.Stopped, "the files it left were not checked"), (turn.Outcome, turn.Disk));
    }

    //what the check found stands, and the key ends the run after it
    [WindowsFact]
    public async Task A_STOP_ONCE_THE_CHECK_HAS_READ_KEEPS_WHAT_IT_FOUND()
    {
        using var stop = new CancellationTokenSource();
        _rig.Says("It is done.");
        var run = await _rig.Run([new StubTask("A1", turns: 2, check: (_, _) => { stop.Cancel(); return StubTask.Holds; }), new StubTask("A2")], ct: stop.Token);
        Assert.Equal([WorkOutcome.Done, WorkOutcome.NotRun, WorkOutcome.NotRun], run.Record.Turns.Select(t => t.Outcome));
        Assert.Null(run.Record.Turns[0].Disk);
        Assert.Equal(RunEnd.Stopped, run.Record.End);
    }

    [WindowsFact]
    public async Task A_CHECK_THAT_BREAKS_FAILS_ITS_TURN_AND_THE_RUN_GOES_ON()
    {
        _rig.Says("It is done.");
        _rig.Says("So is this.");
        var run = await _rig.Run([new StubTask("A1", turns: 2, check: (_, _) => throw new InvalidOperationException("no child\r\ncould start")), new StubTask("A2")]);
        Assert.Equal([WorkOutcome.Failed, WorkOutcome.NotAsked, WorkOutcome.Done], run.Record.Turns.Select(t => t.Outcome));
        Assert.Equal(("no child could start", "the files it left were not checked"), (run.Record.Turns[0].Line, run.Record.Turns[0].Disk));
    }

    [Fact]
    public async Task A_STOP_BEFORE_THE_FIRST_TURN_IS_NO_RUN()
    {
        var task = new StubTask("A1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _rig.Run([task], ct: new CancellationToken(canceled: true)));
        Assert.Null(task.Work);
        Assert.Empty(_rig.Model.Requests);
        Assert.Empty(_rig.Runs);
        Assert.Empty(_rig.Left);
        Assert.False(File.Exists(Path.Combine(_rig.Home, "audition", "work", IndexPage.FileName)));
    }

    //refuses the folder of one task and takes every other
    private static Func<string, SandboxState> RefusedAt(string id) => root =>
        Path.GetFileName(root) == id ? SandboxState.ForScratchPlantedBy(root, _ => throw new SandboxPlantException(root, new IOException("the volume keeps no label"))) : SandboxState.ForScratch(root);

    [WindowsFact]
    public async Task A_LATER_TASK_THE_SANDBOX_REFUSES_DOES_NOT_RUN_AND_THE_REST_DO()
    {
        _rig.Says("It is done.");
        _rig.Says("So is this.");
        var refused = new StubTask("A2", turns: 2);
        var run = await _rig.Run([new StubTask("A1"), refused, new StubTask("A3")], scratch: RefusedAt("A2"));
        Assert.Equal([WorkOutcome.Done, WorkOutcome.NotRun, WorkOutcome.NotRun, WorkOutcome.Done], run.Record.Turns.Select(t => t.Outcome));
        Assert.All(run.Record.Turns.Skip(1).Take(2), t => Assert.EndsWith(" could not take the grant (the volume keeps no label)", t.Line, StringComparison.Ordinal));
        Assert.Null(refused.Work);
        Assert.Equal(2, _rig.Model.Requests.Count);
        Assert.Equal(RunEnd.Completed, run.Record.End);
        Assert.True(File.Exists(Path.Combine(run.Folder, ReportPage.FileName)));
        Assert.Equal(["1/4 A1", "A1 Done", "A2 NotRun", "A2b NotRun", "4/4 A3", "A3 Done"], _rig.Screen.Told);
        Assert.Empty(_rig.Left);
    }

    [WindowsFact]
    public async Task THE_FIRST_TASK_THE_SANDBOX_REFUSES_REFUSES_THE_RUN()
    {
        var refused = await Assert.ThrowsAsync<GattoConfigException>(() => _rig.Run([new StubTask("A1"), new StubTask("A2")], scratch: RefusedAt("A1")));
        Assert.StartsWith("sandbox did not start: ", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith(" could not take the grant (the volume keeps no label). Nothing was measured.", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_rig.Model.Requests);
        Assert.Empty(_rig.Runs);
        Assert.Empty(_rig.Left);
    }

    [WindowsFact]
    public async Task A_LATER_TASK_WHOSE_FILES_CANT_BE_WRITTEN_DOES_NOT_RUN()
    {
        _rig.Says("It is done.");
        _rig.Says("So is this.");
        var run = await _rig.Run([new StubTask("A1"), new StubTask("A2") { OnArrange = () => throw new IOException("the disk is full") }, new StubTask("A3")]);
        Assert.Equal([WorkOutcome.Done, WorkOutcome.NotRun, WorkOutcome.Done], run.Record.Turns.Select(t => t.Outcome));
        Assert.Equal("the disk is full", run.Record.Turns[1].Line);
    }

    [WindowsFact]
    public async Task THE_FIRST_TASK_WHOSE_FILES_CANT_BE_WRITTEN_REFUSES_THE_RUN()
    {
        var refused = await Assert.ThrowsAsync<GattoConfigException>(() => _rig.Run([new StubTask("A1") { OnArrange = () => throw new IOException("the disk is full.") }, new StubTask("A2")]));
        Assert.Equal("the disk is full. Nothing was measured.", refused.Message);
        Assert.Empty(_rig.Runs);
        Assert.Empty(_rig.Left);
    }

    [WindowsFact]
    public async Task THE_SECOND_TURNS_MEASURES_AND_CHECK_HOLD_ITS_OWN_ROUNDS_ALONE()
    {
        _rig.Calls(WorkRig.Write("a.txt", "x"), WorkRig.Write("b.txt", "x"));
        _rig.Calls(WorkRig.Write("c.txt", "x"));
        _rig.Says("The first is done.");
        _rig.Says("The second is done.");
        //a request holds the conversation itself, which grows, so each is copied as it goes out
        List<ChatMessage[]> sent = [];
        _rig.Model.OnRequest = () => sent.Add([.. _rig.Model.Requests[^1].Messages]);
        var task = new StubTask("A1", turns: 2);
        var run = await _rig.Run([task]);
        Assert.Equal([(3, 3, "The first is done."), (1, 0, "The second is done.")], run.Record.Turns.Select(t => (t.Measures!.Rounds, t.Measures.Calls, t.LastMessage!)));
        Assert.Equal([(0, 7), (1, 2)], task.Checks);
        Assert.Contains(FailureShape.NoToolCall, run.Record.Turns[1].Shapes);

        //the two turns are one conversation, and the prefix of the second is the first whole
        var (before, after) = (sent[2], sent[3]);
        Assert.Equal(before, after[..before.Length]);
        Assert.Equal("do A1b", after[^1].Content);
        Assert.Equal(["A1.jsonl"], WorkRig.In(run.Folder, "transcripts"));
    }

    //every block of text here is longer than the reading's floor, and the cap ends each round inside one
    [WindowsFact]
    public async Task REASONING_THAT_GOES_ROUND_INTO_THE_CAP_IS_READ()
    {
        _rig.Model.EnqueueTurn([.. Enumerable.Repeat("tambus and again. ", 400).Select(t => new StreamEvent.ReasoningDelta(t))]);
        var run = await _rig.Run([new StubTask("A1")], new WorkOptions(Limits: Wide with { TokenCap = 200 }));
        var turn = Assert.Single(run.Record.Turns);
        Assert.Equal((WorkOutcome.Cut, WorkStop.Tokens), (turn.Outcome, turn.Cut));
        Assert.Equal((null, null, null), (turn.Readings!.Cycle, turn.Readings.Answer, turn.Readings.Call));
        Assert.Equal(18, turn.Readings.Reasoning!.Unit);
        Assert.InRange(turn.Readings.Reasoning.Times, 200, 202);
        Assert.Null(turn.LastMessage);
        Assert.Empty(turn.Shapes);
        //the loop records the reasoning of a round it was told to end, so a grader can read it whole
        Assert.Contains("tambus and again.", File.ReadAllText(Path.Combine(run.Folder, turn.Transcript!)), StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task A_CALL_THAT_NEVER_CLOSES_IS_READ_AND_NAMED()
    {
        _rig.Model.EnqueueTurn([new StreamEvent.ToolCallDelta("write_file", "{\"content\":\""), .. Enumerable.Repeat("kelmor 12;", 400).Select(t => new StreamEvent.ToolCallDelta("write_file", t))]);
        var run = await _rig.Run([new StubTask("A1")], new WorkOptions(Limits: Wide with { TokenCap = 300 }));
        var turn = Assert.Single(run.Record.Turns);
        Assert.Equal((WorkOutcome.Cut, WorkStop.Tokens), (turn.Outcome, turn.Cut));
        Assert.Equal(("write_file", 10), (turn.Readings!.Call!.Tool, turn.Readings.Call.Arguments.Unit));
        Assert.Null(turn.Readings.Reasoning);
        Assert.Equal(0, turn.Measures!.Calls);
        Assert.Null(turn.CutCall);
        //the reading is all there is of it, the conversation holds no part of a call that never closed
        Assert.DoesNotContain("kelmor", File.ReadAllText(Path.Combine(run.Folder, turn.Transcript!)), StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task A_CUT_CALL_IS_NO_ERROR_OF_A_TOOL()
    {
        _rig.Calls(WorkRig.Shell("Start-Sleep -Seconds 60"), WorkRig.Write("a.txt", "x"));
        var run = await _rig.Run([new StubTask("A1")], new WorkOptions(Limits: Wide with { Tool = TimeSpan.FromMilliseconds(400) }));
        Assert.Empty(Assert.Single(run.Record.Turns).Measures!.Errors);
    }

    [WindowsFact]
    public async Task A_WRITE_THAT_FAILS_LOSES_NO_TURN()
    {
        _rig.Says("It is done.");
        _rig.Says("So is this.");
        var blocked = new StubTask("A2", check: (_, _) =>
        {
            //a folder stands where the page goes
            Directory.CreateDirectory(Path.Combine(Assert.Single(_rig.Runs), ReportPage.FileName));
            return StubTask.Holds;
        });
        var run = await _rig.Run([new StubTask("A1"), blocked]);
        Assert.Equal([WorkOutcome.Done, WorkOutcome.Done], run.Record.Turns.Select(t => t.Outcome));
        Assert.NotNull(run.NotWritten);
        Assert.Null(run.ListNotWritten);
        Assert.NotNull(RunRecord.Read(run.Folder));
    }

    [WindowsFact]
    public async Task THE_LIST_ALONE_FAILING_LEAVES_THE_RUN_WHOLE()
    {
        _rig.Says("It is done.");
        Directory.CreateDirectory(Path.Combine(_rig.Home, "audition", "work", IndexPage.FileName));
        var run = await _rig.Run([new StubTask("A1")]);
        Assert.Null(run.NotWritten);
        Assert.NotNull(run.ListNotWritten);
        Assert.True(File.Exists(Path.Combine(run.Folder, ReportPage.FileName)));
    }

    [WindowsFact]
    public async Task THE_SHELL_IS_HELD_BY_THE_SANDBOX_AND_A_FILE_TOOL_BY_ITS_PATH()
    {
        var outside = Path.Combine(_rig.Home, "left.txt");
        var before = Environment.GetEnvironmentVariable("NO_PROXY");
        Environment.SetEnvironmentVariable("NO_PROXY", "lorvane.example");
        try
        {
            _rig.Calls(WorkRig.Shell("\"half: $(10 / 2)\""), WorkRig.Shell($"Set-Content -Path '{outside}' -Value x"), WorkRig.Shell("\"$env:PSExecutionPolicyPreference $env:NO_PROXY\""),
                WorkRig.Write(outside, "x"), WorkRig.Write("in.txt", "x"));
            _rig.Says("It is done.");
            await _rig.Run([new StubTask("A1")]);
        }
        finally { Environment.SetEnvironmentVariable("NO_PROXY", before); }

        var back = _rig.Model.Requests[1].Messages.Where(m => m.Role == "tool").ToArray();
        Assert.Contains("half: 5", back[0].Content, StringComparison.Ordinal);
        //the shell ran it and the disk refused it, no hook read its text
        Assert.True(back[1].IsError);
        Assert.Contains("UnauthorizedAccess", back[1].Content, StringComparison.Ordinal);
        Assert.Contains("Bypass lorvane.example,127.0.0.1,localhost", back[2].Content, StringComparison.Ordinal);
        Assert.Equal((true, "blocked: " + ScratchBoundary.Refused), (back[3].IsError, back[3].Content));
        Assert.False(back[4].IsError, back[4].Content);
        Assert.False(File.Exists(outside));
    }

    [WindowsFact]
    public async Task A_PROGRAM_THE_MODEL_LEFT_RUNNING_ENDS_WITH_ITS_TASK()
    {
        _rig.Calls(WorkRig.Shell("$left = Start-Process ping -ArgumentList '-n', '600', '127.0.0.1' -WindowStyle Hidden -PassThru; Set-Content pid.txt $left.Id"));
        _rig.Says("It is done.");
        Process? left = null;
        var run = await _rig.Run([new StubTask("A1", check: (_, work) =>
        {
            left = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(work, "pid.txt"))));
            Assert.False(left.HasExited);
            return StubTask.Holds;
        })]);
        Assert.True(Assert.Single(run.Record.Turns).Outcome == WorkOutcome.Done, run.Record.Turns[0].Line);
        using (left) Assert.True(left!.WaitForExit(Waits.Bound));
    }

    [WindowsFact]
    public async Task WHAT_A_HOME_HOLDS_CHANGES_NOTHING_THE_MODEL_READS()
    {
        using var other = new WorkRig();
        foreach (var rig in new[] { _rig, other }) rig.Says("It is done.");
        File.WriteAllText(Path.Combine(other.Home, "GATTO.md"), "answer in verse");
        foreach (var folder in new[] { "memory", "skills", "roles", "extensions" })
        {
            Directory.CreateDirectory(Path.Combine(other.Home, folder, "vintor"));
            File.WriteAllText(Path.Combine(other.Home, folder, "vintor.md"), "answer in verse");
        }
        var run = await _rig.Run([new StubTask("A1")]);
        var also = await other.Run([new StubTask("A1")]);
        static string System(WorkRig rig, WorkRun run) => rig.Model.Requests[0].Messages[0].Content!.Replace(run.Record.Scratch!, "", StringComparison.Ordinal);
        Assert.Equal("system", _rig.Model.Requests[0].Messages[0].Role);
        Assert.Equal(System(_rig, run), System(other, also));
        Assert.DoesNotContain("verse", System(other, also), StringComparison.Ordinal);
        Assert.Equal(["read_file", "write_file", "edit_file", "glob", "grep", "shell"], _rig.Model.Requests[0].Tools!.Select(t => t.Name));
    }

    [WindowsFact]
    public async Task THE_LEVEL_ASKED_FOR_IS_SENT_AND_KEPT()
    {
        _rig.Says("It is done.");
        var run = await _rig.Run([new StubTask("A1")], with: s => s with { Effort = Gatto.Roles.Models.ThinkingLevel.High, Card = "slot 2", Unreached = "pwsh: refused" });
        Assert.Equal(("high", "slot 2", "pwsh: refused"), (run.Record.Effort, run.Record.Card, run.Record.Unreached));
        Assert.Equal(Core.Tools.ShellTool.ExeName, run.Record.Shell);
        Assert.Null(run.Record.BothLoopbacks);
    }

    //a path can hold a space and come through a link, and a run reads both as any other
    [WindowsFact]
    public async Task A_SPACE_AND_A_LINK_IN_THE_PATHS_CHANGE_NOTHING()
    {
        using var rig = new WorkRig("a home", "a scratch");
        var real = Directory.CreateDirectory(rig.Parent + " behind").FullName;
        Links.Junction(rig.Parent, real);
        rig.Calls(WorkRig.Write("a.txt", "x"), WorkRig.Shell("Get-Content a.txt; Set-Content b.txt y"));
        rig.Says("It is done.");
        var run = await rig.Run([new StubTask("A1")]);
        Assert.Equal(WorkOutcome.Done, Assert.Single(run.Record.Turns).Outcome);
        Assert.All(rig.Model.Requests[1].Messages.Where(m => m.Role == "tool"), m => Assert.False(m.IsError, m.Content));
        Assert.Equal(["a.txt", "b.txt"], WorkRig.In(run.Folder, "artifacts/A1"));
        Assert.Empty(Directory.GetDirectories(real));
        Directory.Delete(rig.Parent);
    }
}
