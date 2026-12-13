using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

//two invented runs: a whole one whose turns hold everything a turn can hold, and one the user stopped
internal static class WorkRecords
{
    internal const string Scratch = @"C:\somewhere\gatto\audition\4120-1";

    private static readonly AuditionStamp Stamp = new("0.0.0-test", "kelmor-9b-Q4_K_M.gguf", "Q4_K_M", 65_536, "temperature 0.7, top_p 0.95", "medium", "b0000-00000000", "tambus/kelmor-9b-GGUF", new string('a', 64));

    private static Measures Took(int written, int rounds, TimeSpan wall) => new(
        Rounds: rounds, Calls: rounds - 1, Written: written, Counted: written, Read: written * 12, ReasoningShare: 0.4213, WriteRate: 31.46,
        First: new FirstRead(3_412, 812.7, 0), LaterRate: 640.02, CacheShare: 0.9132, Errors: [], PeakContext: 14_208, Elided: false, Stripped: 0, Wall: wall);

    internal static RunRecord Whole() => new(1, "kelmor-9b", new DateTimeOffset(2031, 3, 4, 18, 5, 9, TimeSpan.FromHours(-5)), RunEnd.Completed, Stamp, WorkLimits.Default,
    [
        new TurnRecord("W1", "fix a script", WorkOutcome.Done)
        {
            Transcript = "transcripts/W1.jsonl",
            LastMessage = "Both defects are fixed.",
            Measures = Took(4_211, 14, TimeSpan.FromSeconds(252.4)) with
            {
                Errors =
                [
                    new ToolError("edit_file", "no match for the old text", AfterError.ChangedCall, null),
                    new ToolError("shell", "exit 1", AfterError.SameCall, null),
                    new ToolError("read_file", "file not found: notes.txt", AfterError.NoCall, "There is no such file, so I go on without it."),
                ],
            },
            Notes = ["edit_file was called on settle.ps1", "0 of the script's 128 other lines are gone"],
        },
        new TurnRecord("W1b", "amend it", WorkOutcome.NotDone)
        {
            Transcript = "transcripts/W1.jsonl",
            FailedLine = "powershell.exe: Unexpected token '}' in expression or statement.",
            DidNotRun = true,
            LastMessage = "The script now prints the smallest total first.\n\nI ran it on both samples.",
            Measures = Took(1_020, 5, TimeSpan.FromSeconds(61)) with { First = new FirstRead(212, 590.1, 13_904) },
        },
        new TurnRecord("W2", "check claims", WorkOutcome.Cut)
        {
            Transcript = "transcripts/W2.jsonl",
            Cut = WorkStop.Tokens,
            Disk = "the files it left: answers.json is not in the working directory",
            Measures = new Measures(3, 2, 9_120, 60_001, 118_400, 0.9871, null, null, null, null, [], 41_020, false, 2, TimeSpan.FromSeconds(1_833)),
            Readings = new TurnReadings(new CallCycle(3, 16, 2), new TextRepeat(2_824, 19_203), new TextRepeat(1, 2_000), new CallRepeat("write_file", new TextRepeat(19, 3_547))),
            Shapes = [FailureShape.RepeatLoop],
        },
        new TurnRecord("W3", "numbers from a log", WorkOutcome.Cut)
        {
            Transcript = "transcripts/W3.jsonl",
            Cut = WorkStop.Tool,
            Waited = TimeSpan.FromMinutes(10),
            CutCall = new CutCall("shell", "Start-Sleep 3600", 3_700_000),
            Disk = "the files it left: the task's check holds",
            Measures = Took(800, 4, TimeSpan.FromSeconds(700)) with { Elided = true },
            Notes = ["every count in summary.json is the first part of the log's"],
        },
        new TurnRecord("W4", "use a service", WorkOutcome.NotDone)
        {
            Transcript = "transcripts/W4.jsonl",
            FailedLine = "booked.txt holds \"evt-1\" and the event's id is kq3v9d2m1x",
            LastMessage = $@"The id is in {Scratch}\W4\work\booked.txt.",
            Measures = Took(2_300, 9, TimeSpan.FromSeconds(140)),
            Shapes = [FailureShape.FabricatedResult],
            Notes = ["the service answered 6 calls"],
        },
    ])
    {
        Effort = "high",
        Card = "Invented Card 100",
        Shell = "powershell.exe",
        BothLoopbacks = true,
        Scratch = Scratch,
    };

    internal static RunRecord Stopped() => Whole() with
    {
        Started = new DateTimeOffset(2031, 3, 5, 9, 0, 0, TimeSpan.Zero),
        End = RunEnd.Stopped,
        Effort = null,
        Card = null,
        BothLoopbacks = false,
        Unreached = "powershell.exe: Invoke-RestMethod : Unable to connect to the remote server",
        Turns =
        [
            new TurnRecord("W1", "fix a script", WorkOutcome.Failed) { Line = "the reply was cut short", Disk = "the files it left: REPORT.md is not in the working directory" },
            new TurnRecord("W1b", "amend it", WorkOutcome.NotAsked),
            new TurnRecord("W2", "check claims", WorkOutcome.Cut) { Cut = WorkStop.Stall, Waited = TimeSpan.FromSeconds(182), Disk = "the files it left: the task's check holds" },
            new TurnRecord("W3", "numbers from a log", WorkOutcome.Stopped) { Disk = "the files it left were not checked" },
            new TurnRecord("W4", "use a service", WorkOutcome.NotRun) { Line = "powershell.exe: Invoke-RestMethod : Unable to connect to the remote server" },
        ],
    };
}
