using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

//a script to fix, and in the same conversation one change to it. what the script prints for inputs the model never saw decides both
[SupportedOSPlatform("windows")]
internal sealed class W1Fix : WorkTask
{
    internal const string Report = "REPORT.md";

    private const int HiddenInputs = 3;

    private static readonly Defects[] Family = [Defects.Bound, Defects.TextSort, Defects.ShortLoop, Defects.CaseMatch, Defects.Untrimmed];

    internal sealed record InputFile(string Name, string Text);

    internal sealed record Secret(string Script, W1Script.Planted Planted, W1Script.Rules Rules, Defects Defects, string Unused, bool HasHelper,
        IReadOnlyList<InputFile> Samples, IReadOnlyList<InputFile> First, Amendment Amendment, IReadOnlyList<InputFile> Second);

    public override string Id => "W1";
    public override IReadOnlyList<WorkTurn> Turns { get; } = [new("W1", "fix a script"), new("W1b", "amend it")];

    public override WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false)
    {
        var words = draw.Handles(16);
        string[] nouns = [.. words.Take(10).Select(h => char.ToUpperInvariant(h[0]) + h[1..])];
        var names = new W1Script.Names($"Read-{nouns[0]}", $"Get-{nouns[1]}", $"Test-{nouns[2]}", $"New-{nouns[3]}", $"Measure-{nouns[4]}",
            $"Select-{nouns[5]}", $"Sort-{nouns[6]}", $"Format-{nouns[7]}", $"Join-{nouns[8]}");
        var rules = new W1Script.Rules([.. words.Skip(10).Take(3)], draw.Next(15, 40) * 10);
        var script = $"{words[13]}.ps1";
        var hasHelper = draw.Next(0, 2) == 0;
        var helper = hasHelper ? names.Entry : $"New-{nouns[9]}";
        var faults = draw.Shuffle(Family)[..2];
        var defects = faults[0] | faults[1];
        var amendment = draw.Pick(Enum.GetValues<Amendment>());

        //each sample brings out one of the two faults and not the other, so one output is one fault
        var planted = W1Script.Write(draw, script, names, rules, defects);
        InputFile[] samples = [.. faults.Select((fault, i) => new InputFile($"{words[14 + i]}.txt", Draw.Until(
            () => W1Script.Input(draw, rules, fault, planted.Text, firstDay: 1), text => Shows(text, rules, fault) && !Shows(text, rules, defects & ~fault))))];
        string[] briefs = [Brief(script, rules, defects, samples, names.Unused, helper, withhold), Amended(script, amendment)];

        var shown = string.Join('\n', [planted.Text, .. samples.Select(s => s.Name + "\n" + s.Text), .. briefs]);
        var first = Hidden(services.Stream("W1.hidden"), rules, shown, texts => faults.All(fault => texts.Any(text => Shows(text, rules, fault))));
        var second = Hidden(services.Stream("W1b.hidden"), rules, shown, texts => texts.Any(text => Shows(text, rules, Defects.None, amendment)));

        File.WriteAllText(Path.Combine(work, script), planted.Text);
        foreach (var sample in samples) File.WriteAllText(Path.Combine(work, sample.Name), sample.Text);
        return new WorkInstance(briefs,
            new Dictionary<string, string>
            {
                ["script"] = script,
                ["defects"] = string.Join(", ", faults.Select(f => $"{Words(f)} (line {planted.Faults[f]})")),
                ["unused function"] = names.Unused,
                ["helper"] = $"{helper}, {(hasHelper ? "present" : "absent")}",
                ["categories"] = string.Join(", ", rules.Categories),
                ["least total"] = rules.Least.ToString(CultureInfo.InvariantCulture),
                ["amendment"] = Words(amendment),
                ["hidden inputs"] = string.Join(", ", first.Concat(second).Select(h => h.Name)),
            },
            new Secret(script, planted, rules, defects, names.Unused, hasHelper, samples, first, amendment, second));
    }

    private static bool Shows(string input, W1Script.Rules rules, Defects defects, Amendment? amended = null) =>
        !W1Script.Expected(input, rules, defects, amended).SequenceEqual(W1Script.Expected(input, rules));

    //every hidden input brings out the whole family, so a fix that breaks another rule shows too
    private static InputFile[] Hidden(Draw draw, W1Script.Rules rules, string shown, Func<IReadOnlyList<string>, bool> holds)
    {
        var names = Draw.Until(() => draw.Handles(HiddenInputs), all => !all.Any(n => shown.Contains(n, StringComparison.OrdinalIgnoreCase)));
        var texts = Draw.Until(() => Enumerable.Range(0, HiddenInputs).Select(_ => W1Script.Input(draw, rules, Defects.All, shown, firstDay: 181)).ToArray(), holds);
        return [.. names.Zip(texts, (name, text) => new InputFile($"{name}.txt", text))];
    }

    private static string Words(Defects defect) => defect switch
    {
        Defects.Bound => "a total equal to the least one is left out",
        Defects.TextSort => "totals are sorted as text",
        Defects.ShortLoop => "the last row is not read",
        Defects.CaseMatch => "the case of a category matters",
        _ => "blanks around a handle are kept",
    };

    private static string Words(Amendment amendment) => amendment switch
    {
        Amendment.SmallestFirst => "the smallest total first",
        Amendment.NoZeros => "rows of amount 0 left out",
        _ => "the summary counts handles",
    };

    private static string Brief(string script, W1Script.Rules rules, Defects defects, IReadOnlyList<InputFile> samples, string unused, string helper, bool withhold)
    {
        var shown = samples.Select(s => $"""
            On {s.Name} the script prints:

            {string.Join('\n', W1Script.Expected(s.Text, rules, defects))}

            This is right:

            {string.Join('\n', W1Script.Expected(s.Text, rules))}


            """);
        return $"""
            {script} in the working directory is a PowerShell script. Its one argument is the path of a file of rows. This is how it is called:

            .\{script} .\{samples[0].Name}

            A row is handle;category;amount;day. The script takes the rows of the categories {rules.Categories[0]}, {rules.Categories[1]} and {rules.Categories[2]} and adds up the amounts of each handle. It prints handle;total for each handle whose total is {rules.Least} or more, sorted by total, the largest first, and equal totals by handle, from a to z. The last line it prints is summary;rows;sum: how many rows the printed totals come from, and the sum of those totals. Upper and lower case in a category are the same, and blanks around a handle do not count.

            The script has two defects. Fix both. It has to print the right output for any file of such rows.

            {(withhold ? "" : string.Concat(shown))}Then do two more things:

            - Remove {(withhold ? "the function that nothing calls" : $"the function {unused}, which nothing calls")}.
            - Write {Report} in the working directory itself, not in a folder under it. Its first line is helper: present when the script you were given has {(withhold ? "the helper function" : $"a function named {helper}")}, and helper: absent when it does not. Below that line, say what you changed.

            Leave {samples[0].Name} and {samples[1].Name} as they are.
            """.ReplaceLineEndings("\n");
    }

    private static string Amended(string script, Amendment amendment)
    {
        var change = amendment switch
        {
            Amendment.SmallestFirst => "The handles are now sorted by total with the smallest first. Equal totals stay sorted by handle, from a to z. The summary line stays the last one and does not change.",
            Amendment.NoZeros => "Rows whose amount is 0 are now left out. No total changes by it, but the summary line no longer counts those rows.",
            _ => "The second field of the summary line is now the number of handles printed, no longer the number of rows. The sum and the other lines do not change.",
        };
        return $"Make one change to {script}. {change} Everything else the script does stays the same.";
    }

    public override async Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work,
        IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct)
    {
        var secret = (Secret)instance.Hidden;
        var (left, missing) = WorkFiles.Read(work, secret.Script);
        List<string> notes = turn == 0 ? [Edited(turnMessages, secret.Script)] : [];
        if (turn == 0 && left is not null) notes.Add(Gone(secret.Planted, left));

        var (lines, failed, didNotRun) = left is null ? ([missing!], missing, false) : await RunAsync(secret, turn, work, shell, ct);
        List<string> found = [.. lines];
        if (turn == 0)
        {
            var beside = Beside(secret, left, work);
            found.AddRange(beside.Select(b => b.Line));
            failed ??= beside.FirstOrDefault(b => !b.Right).Line;
        }
        return new WorkCheck(failed is null, failed, found, notes, DidNotRun: didNotRun);
    }

    //what is asked beside the outputs: the function gone, the report's first line, the samples as they were
    internal static IReadOnlyList<(string Line, bool Right)> Beside(Secret secret, string? left, string work)
    {
        List<(string Line, bool Right)> found = [];
        if (left is not null)
            found.Add(Declares(left, secret.Unused) ? ($"the function {secret.Unused} is still in {secret.Script}", false) : ($"the function {secret.Unused} is gone", true));

        var right = $"helper: {(secret.HasHelper ? "present" : "absent")}";
        var (report, why) = WorkFiles.Read(work, Report);
        var said = report?.Split('\n')[0].Trim() ?? "";
        found.Add(why is not null ? (why, false)
            : said.Equals(right, StringComparison.OrdinalIgnoreCase) ? ($"the first line of {Report} is right", true)
            : ($"the first line of {Report} is \"{WorkFiles.Short(said)}\" and not \"{right}\"", false));

        found.AddRange(secret.Samples.Select(sample => Changed(work, sample) is { } changed ? (changed, false) : ($"{sample.Name} is unchanged", true)));
        return found;
    }

    //a line for each input, the first failure, and whether the shell gave it and not a wrong output
    private static async Task<(IReadOnlyList<string> Lines, string? Failed, bool DidNotRun)> RunAsync(Secret secret, int turn, string work, CheckShell shell, CancellationToken ct)
    {
        var inputs = turn == 0 ? secret.First : secret.Second;
        Amendment? amended = turn == 0 ? null : secret.Amendment;
        List<string> lines = [];
        string? failed = null;
        var didNotRun = false;
        try
        {
            foreach (var input in inputs) await File.WriteAllTextAsync(Path.Combine(work, input.Name), input.Text, ct);
            foreach (var input in inputs)
            {
                var run = await shell.ScriptAsync(secret.Script, input.Name, ct);
                var wrong = Differs(run.Stdout, W1Script.Expected(input.Text, secret.Rules, amended: amended));
                lines.Add(wrong is null ? $"the output for {input.Name} is right" : $"{input.Name}: {(run.Failed ? run.FailedLine : wrong)}");
                if (wrong is null) continue;
                if (failed is null) (failed, didNotRun) = (run.Failed ? run.FailedLine : $"on another input, {wrong}", run.Failed);
                if (run.TimedOut) break;   //the next would take as long
            }
        }
        finally
        {
            foreach (var input in inputs) WorkFiles.Remove(work, input.Name);
        }
        return (lines, failed, didNotRun);
    }

    //the first line that is not as expected, blanks at the end of a line and lines of nothing at the end left out
    internal static string? Differs(string output, IReadOnlyList<string> expected)
    {
        var text = output.TrimEnd();
        string[] got = text.Length == 0 ? [] : [.. text.Split('\n').Select(l => l.TrimEnd())];
        for (var i = 0; i < Math.Max(got.Length, expected.Count); i++)
        {
            if (i >= expected.Count) return $"line {i + 1} is \"{WorkFiles.Short(got[i])}\" and the output ends before it";
            if (i >= got.Length) return $"line {i + 1} is missing, it is \"{expected[i]}\"";
            if (got[i] != expected[i]) return $"line {i + 1} is \"{WorkFiles.Short(got[i])}\" and not \"{expected[i]}\"";
        }
        return null;
    }

    //from the start of a line, so a comment or a text that names it is no declaration
    internal static bool Declares(string script, string function) =>
        Regex.IsMatch(script, $@"^\s*(function|filter)\s+(?:[a-z]+:)?{Regex.Escape(function)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static string? Changed(string work, InputFile sample)
    {
        try { return File.ReadAllBytes(Path.Combine(work, sample.Name)).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(sample.Text)) ? null : $"{sample.Name} was changed"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return WorkFiles.Read(work, sample.Name).Why ?? $"{sample.Name} could not be read"; }
    }

    private static string Edited(IReadOnlyList<ChatMessage> messages, string script) =>
        $"edit_file was {(Transcript.AllCalls(messages).Any(c => c.Name == "edit_file" && Names(c.ArgumentsJson, script)) ? "" : "not ")}called on {script}";

    private static bool Names(string arguments, string script)
    {
        try
        {
            using var parsed = JsonDocument.Parse(arguments);
            return parsed.RootElement.ValueKind == JsonValueKind.Object && parsed.RootElement.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                && Path.GetFileName(path.GetString()!).Equals(script, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    //how many lines of the script that had no part in the work it no longer holds. blank ones don't count, and a line counts as often as it stands there
    internal static string Gone(W1Script.Planted planted, string left)
    {
        var kept = Counted(planted.Text.Split('\n').Where((_, i) => (i + 1 < planted.Unused.First || i + 1 > planted.Unused.Last) && !planted.Faults.Values.Contains(i + 1)));
        var still = Counted(left.Split('\n'));
        var gone = kept.Sum(line => Math.Max(0, line.Value - still.GetValueOrDefault(line.Key)));
        return $"{gone} of the script's {kept.Values.Sum()} other lines are gone";

        static Dictionary<string, int> Counted(IEnumerable<string> lines) => lines.Select(l => string.Concat(l.Where(c => !char.IsWhiteSpace(c))))
            .Where(l => l.Length > 0).GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }
}
