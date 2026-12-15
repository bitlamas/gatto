using System.Globalization;
using System.Text;

namespace Gatto.Roles.Audition.Work;

//one turn for a grader: the brief as it was sent, null when it never was, what the check found, and the files gatto wrote beside the turn's own
internal sealed record GradedTurn(string Id, string Label, string? Brief, IReadOnlyList<string> Found, string? Disk = null, IReadOnlyCollection<string>? Files = null);

internal sealed record GradedTask(string Id, IReadOnlyDictionary<string, string> Drawn, IReadOnlyList<GradedTurn> Turns);

//what a reader outside gatto needs to judge the run. it holds the answers, so its caller writes it after the last task and never before
internal static class GradingFile
{
    internal const string FileName = "GRADING.md";

    public static string Text(int set, Int128 seed, string model, IReadOnlyList<GradedTask> tasks)
    {
        var text = new StringBuilder();
        Line($"# {model} on work set {set}");
        Line($"The seed of the run is {seed.ToString(CultureInfo.InvariantCulture)}. No model judged it, and this folder is whole for a reader who wants to.");
        foreach (var task in tasks)
        {
            Line($"## {task.Id}");
            if (task.Drawn.Count > 0) Line("What gatto drew:\n\n" + string.Join('\n', task.Drawn.Select(d => $"- {d.Key}: {d.Value}")));
            foreach (var turn in task.Turns) Turn(task.Id, turn);
        }
        Line("## What gatto looks for in a turn");
        Line($"- Calls that come round: the smallest round of one to {Readings.LongestPeriod} calls that stood {Readings.WholeRounds} times or more in a row, two calls being the same when their names and the values of their arguments are. "
            + "It reads no result. A round broken by another call is not found, and an honest command given three times in a row is.");
        Line($"- Text that ends in one block: the shortest block that the end of one reasoning, one answer or one tool call's arguments repeats, {Readings.WholeRepeats} whole times or more and over {WorkWords.Number(Readings.RepeatedCharacters)} characters or more. "
            + "It reads an exact repeat and nothing looser, so a runaway that changes as it goes is not found, nor a loop the model left and wrote on after. A long enough line of one separator is, and so is a call that writes a file ending in repeated lines.");
        Line("No rule looks for a tool call written as prose.");
        return text.ToString().TrimEnd('\n') + "\n";

        void Line(string paragraph) => text.Append(paragraph.ReplaceLineEndings("\n")).Append("\n\n");

        void Turn(string task, GradedTurn turn)
        {
            Line($"### {turn.Id}, {turn.Label}");
            if (turn.Brief is not { } brief)
            {
                Line("This turn was not sent.");
                return;
            }
            Line("The brief:");
            var fence = Fence(brief);
            Line($"{fence}text\n{brief.TrimEnd('\n')}\n{fence}");
            if (turn.Found.Count > 0) Line("The check read:\n\n" + string.Join('\n', turn.Found.Select(f => $"- {f}")));
            if (turn.Disk is { } disk) Line($"The check did not decide this turn. In its words, {disk}.");
            Line($"The conversation is in {RunRecord.Conversation(task)} and the files the turn left are in {RunRecord.Artifacts(turn.Id)}.{(turn.Files is { Count: > 0 } files ? $" gatto wrote {string.Join(", ", files)} there." : "")}");
        }
    }

    //longer than any run of back quotes in the text, so the text can't close it
    private static string Fence(string text)
    {
        var (longest, run) = (2, 0);
        foreach (var c in text) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        return new string('`', longest + 1);
    }
}
