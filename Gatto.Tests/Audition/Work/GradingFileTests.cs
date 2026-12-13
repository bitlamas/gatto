using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
public sealed class GradingFileTests
{
    [Fact]
    public void EACH_TURN_HAS_ITS_BRIEF_ITS_VALUES_AND_WHAT_WAS_FOUND()
    {
        var text = GradingFile.Text(1, 4120, "kelmor-9b",
        [
            new GradedTask("W1", new Dictionary<string, string> { ["script"] = "settle.ps1", ["least total"] = "240" },
            [
                new GradedTurn("W1", "fix a script", "Fix it.\r\n\r\n```\n.\\settle.ps1\n```\n", ["the output for a.txt is right", "the function Join-Kelmor is gone"]),
                new GradedTurn("W1b", "amend it", null, []),
            ]),
            new GradedTask("W4", new Dictionary<string, string> { ["title"] = "tambus dokvil" },
                [new GradedTurn("W4", "use a service", "Book it.", [], "the files it left were not checked", ["start-state.json", "end-state.json", "calls.json"])]),
        ]);
        Assert.Equal("""
            # kelmor-9b on work set 1

            The seed of the run is 4120. No model judged it, and this folder is whole for a reader who wants to.

            ## W1

            What gatto drew:

            - script: settle.ps1
            - least total: 240

            ### W1, fix a script

            The brief:

            ````text
            Fix it.

            ```
            .\settle.ps1
            ```
            ````

            The check read:

            - the output for a.txt is right
            - the function Join-Kelmor is gone

            The conversation is in transcripts/W1.jsonl and the files the turn left are in artifacts/W1/.

            ### W1b, amend it

            This turn was not sent.

            ## W4

            What gatto drew:

            - title: tambus dokvil

            ### W4, use a service

            The brief:

            ```text
            Book it.
            ```

            The check did not decide this turn. In its words, the files it left were not checked.

            The conversation is in transcripts/W4.jsonl and the files the turn left are in artifacts/W4/. gatto wrote start-state.json, end-state.json, calls.json there.

            ## What gatto looks for in a turn

            - Calls that come round: the smallest round of one to 6 calls that stood 3 times or more in a row, two calls being the same when their names and the values of their arguments are. It reads no result. A round broken by another call is not found, and an honest command given three times in a row is.

            - Text that ends in one block: the shortest block that the end of one reasoning, one answer or one tool call's arguments repeats, 3 whole times or more and over 2,000 characters or more. It reads an exact repeat and nothing looser, so a runaway that changes as it goes is not found, nor a loop the model left and wrote on after. A long enough line of one separator is, and so is a call that writes a file ending in repeated lines.

            No rule looks for a tool call written as prose.

            """.ReplaceLineEndings("\n"), text);
    }

    [Fact]
    public void A_TASK_THAT_NEVER_STARTED_DREW_NOTHING()
    {
        var text = GradingFile.Text(1, 4120, "kelmor-9b", [new GradedTask("W4", new Dictionary<string, string>(), [new GradedTurn("W4", "use a service", null, [])])]);
        Assert.Contains("\n\n## W4\n\n### W4, use a service\n\nThis turn was not sent.\n\n", text, StringComparison.Ordinal);
    }

    //the port is the system's, so it is the one value a seed doesn't fix
    [Fact]
    public void A_SEED_GIVES_ONE_FILE()
    {
        string Drawn(int seed)
        {
            var root = Directory.CreateTempSubdirectory("gatto-work-grading-").FullName;
            using var services = new WorkServices(seed);
            try
            {
                return Regex.Replace(GradingFile.Text(WorkSet.Number, seed, "kelmor-9b", [.. WorkSet.One.Select(task =>
                {
                    var drawn = task.Arrange(root, services.Stream(task.Id), services);
                    return new GradedTask(task.Id, drawn.Drawn, [.. task.Turns.Zip(drawn.Briefs, (turn, brief) => new GradedTurn(turn.Id, turn.Label, brief, []))]);
                })]), @"127\.0\.0\.1:\d+", "127.0.0.1:0");
            }
            finally { Directory.Delete(root, recursive: true); }
        }
        Assert.Equal(Drawn(7), Drawn(7));
        Assert.NotEqual(Drawn(7), Drawn(8));
    }
}
