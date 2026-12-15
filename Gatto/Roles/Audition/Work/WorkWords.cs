using System.Globalization;
using Gatto.Core;

namespace Gatto.Roles.Audition.Work;

//the words for what became of a turn and of a run, one home for the page and the terminal's rows
internal static class WorkWords
{
    internal const string WindowsOnly = "the work audition runs on Windows. Nothing was measured.";

    //a turn that was not asked says why, which is the outcome of the turn before it
    public static string Outcome(IReadOnlyList<TurnRecord> turns, int at)
    {
        var turn = turns[at];
        return turn.Outcome switch
        {
            WorkOutcome.Done => "done",
            WorkOutcome.NotDone => "not done",
            WorkOutcome.Cut => turn.Cut switch
            {
                WorkStop.Tokens => "cut at the token cap",
                WorkStop.Rounds => "cut at the round cap",
                WorkStop.Tool => $"cut after one tool call ran for {ElapsedText.Of(turn.Waited ?? TimeSpan.Zero)}",
                _ => $"cut after nothing came back for {ElapsedText.Of(turn.Waited ?? TimeSpan.Zero)}",
            },
            WorkOutcome.Failed => $"failed: {turn.Line}",
            WorkOutcome.Stopped => "stopped",
            WorkOutcome.NotAsked => at == 0 ? "not asked" : $"not asked: {turns[at - 1].Id} {turns[at - 1].Outcome switch
            {
                WorkOutcome.Cut => "was cut",
                WorkOutcome.Failed => "failed",
                _ => "was not done",
            }}",
            _ => "not run",
        };
    }

    //done is counted against the turns that ended on their own, the rest are named by what ended them. null when the run reached no turn
    public static string? Count(IReadOnlyList<TurnRecord> turns)
    {
        if (turns.All(t => t.Outcome == WorkOutcome.NotRun)) return null;
        int Of(WorkOutcome outcome) => turns.Count(t => t.Outcome == outcome);
        var decided = Of(WorkOutcome.Done) + Of(WorkOutcome.NotDone);
        string[] parts =
        [
            decided > 0 ? $"{Of(WorkOutcome.Done)} of {decided} done" : "",
            .. new[] { (WorkOutcome.Cut, "cut"), (WorkOutcome.Failed, "failed"), (WorkOutcome.Stopped, "stopped"), (WorkOutcome.NotAsked, "not asked"), (WorkOutcome.NotRun, "not run") }
                .Select(p => Of(p.Item1) is > 0 and var n ? $"{n} {p.Item2}" : ""),
        ];
        return string.Join(", ", parts.Where(p => p.Length > 0));
    }

    //the same on every machine, with a comma at the thousands and one decimal when there is one
    public static string Number(double value) => value.ToString("#,0.#", CultureInfo.InvariantCulture);
}
