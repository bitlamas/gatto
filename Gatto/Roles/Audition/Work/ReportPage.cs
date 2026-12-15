using System.Globalization;
using Gatto.Core;

namespace Gatto.Roles.Audition.Work;

//the page of one run, made from its record alone. it shows what was measured, and no sentence of its own about what the model claimed
internal static class ReportPage
{
    internal const string FileName = "report.html";

    private const string NotReported = "not reported";

    public static string Html(RunRecord run)
    {
        var count = WorkWords.Count(run.Turns);
        return PageParts.Page($"work audition, {run.Model}", $"""
            <h1>{E(run.Model)}</h1>
            <p class="lede">One run of work set {run.Set}. Every number here is this run's.</p>
            <div class="facts"><span><b>{Ended(run.End)}</b></span><span>Started <b>{Date(run.Started)}</b></span><span>gatto <b>{E(run.Stamp.GattoBuild)}</b></span></div>

            <h2>What ran</h2>
            {Says(Stamp(run), run.Scratch)}

            <h2>The turns</h2>
            <div class="box">{PageParts.Cat("perch", Sprites.Perch)}<table><thead><tr><th>Turn</th><th></th><th>Outcome</th><th class="num">Time</th></tr></thead><tbody>
            {string.Join('\n', run.Turns.Select((t, i) => $"""<tr><td>{E(t.Id)}</td><td>{E(t.Label)}</td><td>{E(WorkWords.Outcome(run.Turns, i))}</td><td class="num">{Time(t)}</td></tr>"""))}
            </tbody></table>{(count is null ? "" : $"""<p class="count">{E(count)}</p>""")}</div>

            {string.Join("\n", run.Turns.Select((t, i) => Turn(run, t, i)))}
            <h2>What the run does not show</h2>
            <div class="walkway">{PageParts.Cat("walk", Sprites.Walk)}<p>The tasks could write in their own folder alone. Nothing stopped them from reading elsewhere or using the network. The transcripts in this folder hold whatever a task read.</p>
            <p>The set does not test compiled code, a context past what the tasks reach, compaction, memory, pictures, a refused write tried again, anything a person must judge, or the network.</p></div>
            <footer>Written by gatto. No model judged this run. What was asked, drawn and found is in <a href="{GradingFile.FileName}">{GradingFile.FileName}</a>.</footer>
            """);

        string E(string? text) => PageParts.Safe(text, run.Scratch);
    }

    private static string Ended(RunEnd end) => end switch
    {
        RunEnd.Completed => "Completed",
        RunEnd.Stopped => "Stopped",
        _ => "The server stopped",
    };

    internal static string Date(DateTimeOffset at) => at.ToString("d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture);

    private static string Time(TurnRecord turn) => turn.Measures is { } took ? ElapsedText.Of(took.Wall) : "";

    private static string Tokens(double n) => $"{WorkWords.Number(n)} {(n == 1 ? "token" : "tokens")}";

    private static string Rate(double? rate) => rate is { } r ? $"{WorkWords.Number(r)} tok/s" : NotReported;

    private static string Share(double? share) => share is { } s ? $"{WorkWords.Number(Math.Round(s * 100))}%" : NotReported;

    private static string Says(IEnumerable<(string Key, string? Value)> rows, string? scratch) =>
        $"""<dl class="says">{string.Concat(rows.Where(r => r.Value is not null).Select(r => $"<div><dt>{PageParts.Safe(r.Key)}</dt><dd>{PageParts.Safe(r.Value, scratch)}</dd></div>"))}</dl>""";

    private static IEnumerable<(string Key, string? Value)> Stamp(RunRecord run)
    {
        var (stamp, limits) = (run.Stamp, run.Limits);
        yield return ("file", stamp.ModelFileName);
        yield return ("quant", stamp.Quant ?? NotReported);
        yield return ("from", stamp.RepoId);
        yield return ("sha256", stamp.Sha256 ?? "the file could not be read");
        yield return ("context", Tokens(stamp.Context));
        yield return ("sampling", stamp.SamplingNote);
        yield return ("thinking", run.Effort is { } asked && asked != stamp.ThinkingNote ? $"{stamp.ThinkingNote}, and {asked} was asked for" : stamp.ThinkingNote);
        yield return ("server", stamp.Server ?? NotReported);
        yield return ("card", run.Card ?? NotReported);
        yield return ("PowerShell", run.Shell ?? NotReported);
        yield return ("service", run.Unreached is { } line ? $"the shell did not reach it: {line}" : run.BothLoopbacks == false ? "it answered on 127.0.0.1 alone, not on ::1" : null);
        yield return ("limits", $"a turn: {Tokens(limits.TokenCap)}, {limits.Rounds} rounds, {ElapsedText.Of(limits.FirstToken)} to a first token, {ElapsedText.Of(limits.Stall)} of silence. a tool call: {ElapsedText.Of(limits.Tool)}");
    }

    private static string Turn(RunRecord run, TurnRecord turn, int at)
    {
        List<string> parts = [$"<div class=\"rule\">{PageParts.Cat("small", Sprites.Walk)}</div>", $"<h2>{E(turn.Id)}&ensp;{E(turn.Label)}</h2>", $"<p>{E(WorkWords.Outcome(run.Turns, at))}</p>"];
        if (turn.Outcome == WorkOutcome.NotRun && turn.Line is { } line) parts.Add($"""<div class="note"><pre>{E(line)}</pre></div>""");
        if (turn.CutCall is { } call)
            parts.Add($"""<div class="note"><pre>{E(call.Tool)}: {E(call.Text)}{(call.TimeoutMs is { } ms ? $", timeout_ms {ms.ToString(CultureInfo.InvariantCulture)}" : "")}</pre></div>""");
        if (turn.Disk is { } disk) parts.Add($"""<p class="note">{E(disk)}</p>""");
        if (turn.Outcome == WorkOutcome.NotDone)
            parts.Add($"""
                <div class="pair"><div><h3>{(turn.DidNotRun ? "The script did not run" : "The check found")}</h3><pre>{E(turn.FailedLine)}</pre></div>
                <div><h3>The model's last message</h3><pre>{E(turn.LastMessage ?? "none")}</pre></div></div>
                """);
        if (turn.Measures is { } took)
        {
            parts.Add($"<div class=\"figures\">{PageParts.Cat("sits", Sprites.OfTurn(at))}{Says(Figures(turn.Outcome, took, run.Stamp.Context), run.Scratch)}</div>");
            if (took.Errors.Count > 0)
                parts.Add($"<h3>{Plural.Of(took.Errors.Count, "tool error")}</h3>\n<ul>{string.Join('\n', took.Errors.Select(e => $"<li>{E(e.Tool)}: {E(e.Line)}<br><span>{After(e.Then)}</span>{(e.Reply is { } reply ? $"<pre>{E(reply)}</pre>" : "")}</li>"))}</ul>");
        }
        //a loop is already there as its cycle of calls, with what was seen and no cause
        string[] seen = [.. Readings.Words(turn.Readings), .. TaskWords.OfWork(turn.Shapes.Where(s => s != FailureShape.RepeatLoop)), .. turn.Notes];
        if (seen.Length > 0) parts.Add($"<h3>Seen in this turn</h3>\n<ul>{string.Join('\n', seen.Select(s => $"<li>{E(s)}</li>"))}</ul>");
        if (turn.Transcript is { } path) parts.Add($"""<p class="count">The conversation: <a href="{E(path)}">{E(path)}</a></p>""");
        return string.Join('\n', parts) + "\n";

        string E(string? text) => PageParts.Safe(text, run.Scratch);
    }

    private static string After(AfterError then) => then switch
    {
        AfterError.SameCall => "then the same call again",
        AfterError.ChangedCall => "then a changed call",
        _ => "then no call",
    };

    private static IEnumerable<(string Key, string? Value)> Figures(WorkOutcome outcome, Measures took, int context)
    {
        //a round that was cut left no reply, so the server's count doesn't hold it
        var inRound = outcome is WorkOutcome.Cut or WorkOutcome.Stopped or WorkOutcome.Failed && took.Counted != took.Written;
        yield return ("written", (took.Written is { } w ? Tokens(w) + (inRound ? " by the server's count" : "") : NotReported + (inRound ? " by the server" : ""))
            + (inRound ? $"; the cap counted {WorkWords.Number(took.Counted)}, the last round with them" : ""));
        yield return ("reasoning", took.ReasoningShare is { } share ? $"{Share(share)} of the characters written" : null);
        yield return ("read", took.Read is { } r ? Tokens(r) : NotReported);
        yield return ("requests", $"{Plural.Of(took.Rounds, "round")}, {Plural.Of(took.Calls, "tool call")}");
        yield return ("write rate", Rate(took.WriteRate));
        yield return ("first read", took.First is { } first ? $"{Tokens(first.Tokens)} at {Rate(first.Rate)}, {first.Held switch
        {
            0 => "cold",
            { } held => $"with {Tokens(held)} already held",
            null => "and the server did not say what it already held",
        }}" : NotReported);
        yield return ("later reads", Rate(took.LaterRate));
        yield return ("from the cache", took.CacheShare is null ? NotReported : $"{Share(took.CacheShare)} of the tokens read");
        yield return ("peak context", took.PeakContext is { } peak ? $"{WorkWords.Number(peak)} of {Tokens(context)}" : NotReported);
        yield return ("elision", took.Elided ? "ran" : "did not run");
        yield return ("control tokens", $"{WorkWords.Number(took.Stripped)} stripped");
    }
}
