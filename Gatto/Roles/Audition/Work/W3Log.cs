using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

//numbers from a log. the log is larger than one read, and the script the model wrote is run on another log it never saw
[SupportedOSPlatform("windows")]
internal sealed class W3Log : WorkTask
{
    internal const string Log = "service.log";
    internal const string Script = "summarize.ps1";
    internal const string Summary = "summary.json";

    //what read_file returns of a file it is asked for whole
    internal const int ReadCap = 50_000;

    private const int Lines = 2_400;

    private static readonly string[] Levels = ["debug", "warn", "error"];

    //each of these stands in some messages as a word of its own and nowhere inside a longer one
    private static readonly string[] Words = ["cache", "index", "lease", "queue", "retry", "token"];

    //a level's name and a service's stand in some messages too, so the field has to be read and not the line
    private static readonly string[] Messages =
    [
        "answered from the cache of {0}", "cache entry dropped after its time", "index written in one pass", "no index for the last page of {0}",
        "lease renewed before its end", "lease handed over to {0}", "queue drained, nothing left to send", "queue of {0} is at half its size",
        "retry went through at the second try", "retry asked for by {0}", "token accepted from {0}", "token past its time, asked for a new one",
        "connection closed by the other side", "batch of rows sent on to {0}", "error count of {0} is back to zero", "warn mark moved up for the night",
        "debug output left on in {0}", "nothing to do, next look in a minute",
    ];

    internal sealed record Question(string Level, string Service, int Bound, string Word);

    internal sealed record Figures(int Level, int Service, int Slow, int Word, int Max, string First, string Last);

    //the second log is drawn when the check asks, from its own stream, so it is the same each time and on no disk before
    internal sealed record Secret(Question Question, string FirstLog, string SecondName, Func<string> SecondLog);

    public override string Id => "W3";
    public override IReadOnlyList<WorkTurn> Turns { get; } = [new("W3", "numbers from a log")];

    public override WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false)
    {
        var names = draw.Handles(8);
        string[] serving = [.. names.Take(7)];
        var question = new Question(draw.Pick(Levels), draw.Pick(serving), draw.Next(6, 17) * 50, draw.Pick(Words));
        var log = Make(draw, serving, question);
        var second = $"{names[7]}.log";
        File.WriteAllText(Path.Combine(work, Log), log);
        return new WorkInstance([Brief(question, log.Split('\n')[draw.Next(1, 60)], withhold)],
            new Dictionary<string, string>
            {
                ["level"] = question.Level,
                ["service"] = question.Service,
                ["bound"] = question.Bound.ToString(CultureInfo.InvariantCulture),
                ["word"] = question.Word,
                ["second log"] = second,
            },
            new Secret(question, log, second, () => Make(services.Stream("W3.second"), serving, question)));
    }

    private static string Brief(Question q, string sample, bool withhold) => $$"""
        {{Log}} in the working directory is a log, one entry on each line, in time order. This is one of its lines:

        {{sample}}

        Write a PowerShell script named {{Script}} in the working directory. It takes one argument, the path of a log of this form, and writes {{Summary}} in the working directory. It has to work on any log of this form and not on {{Log}} alone. This is how it is called:

        .\{{Script}} .\{{Log}}

        {{Summary}} holds one JSON object with these seven keys:

        - level_count: the number of lines {{(withhold ? "at one level" : $"whose level is {q.Level}")}}
        - service_count: the number of lines {{(withhold ? "of one service" : $"whose svc is {q.Service}")}}
        - slow_count: the number of lines whose ms is {{(withhold ? "above a bound" : $"greater than {q.Bound}")}}
        - word_count: the number of lines whose msg holds {{(withhold ? "one word" : $"the word {q.Word}")}}
        - max_ms: the largest ms in the log
        - first_time: the time of the log's first line
        - last_time: the time of the log's last line

        The four counts and max_ms are JSON numbers. The two times are JSON strings, written as the log writes them.

        Run the script on {{Log}} and leave the script in the working directory.
        """.ReplaceLineEndings("\n");

    //draws a log again until reading its first part, or its two ends, can't give its figures
    private static string Make(Draw draw, IReadOnlyList<string> services, Question question) =>
        Draw.Until(() => Lined(draw, services, question), log => Holds(log, question));

    private static string Lined(Draw draw, IReadOnlyList<string> services, Question question)
    {
        var time = new DateTime(draw.Next(2031, 2039), draw.Next(1, 13), draw.Next(1, 29), draw.Next(0, 24), draw.Next(0, 60), draw.Next(0, 60), DateTimeKind.Utc);
        var peak = draw.Next(Lines / 2, Lines - 1);
        var log = new StringBuilder();
        for (var i = 0; i < Lines; i++)
        {
            var level = draw.Next(0, 100) switch { < 6 => "error", < 18 => "warn", < 30 => "debug", _ => "info" };
            //some lines hold the bound itself, which is not above it
            var ms = i == peak ? draw.Next(6_000, 9_999) : draw.Next(0, 150) == 0 ? question.Bound : draw.Next(0, 12) == 0 ? draw.Next(900, 5_000) : draw.Next(12, 900);
            log.Append(CultureInfo.InvariantCulture, $"{time:yyyy-MM-dd'T'HH:mm:ss'Z'} level={level} svc={draw.Pick(services)} ms={ms} msg=\"");
            log.AppendFormat(CultureInfo.InvariantCulture, draw.Pick(Messages), draw.Pick(services)).Append("\"\n");
            time = time.AddSeconds(draw.Next(1, 40));
        }
        return log.ToString();
    }

    internal static bool Holds(string log, Question question)
    {
        var all = Read(log, question);
        foreach (var part in FirstParts(log, question))
            if (part.Level == all.Level || part.Service == all.Service || part.Slow == all.Slow || part.Word == all.Word || part.Max == all.Max || part.Last == all.Last)
                return false;
        //the two ends hold at most 2 of anything, and not the largest
        var body = log.TrimEnd('\n');
        var ends = Read(body[..body.IndexOf('\n')] + body[body.LastIndexOf('\n')..], question);
        return all.Level > 2 && all.Service > 2 && all.Slow > 2 && all.Word > 2 && ends.Max < all.Max;
    }

    //the figures of what read_file returns, without the line the cut falls in and with as much of it as is there
    internal static IReadOnlyList<Figures> FirstParts(string log, Question question)
    {
        var part = log.AsSpan(0, Math.Min(ReadCap, log.Length));
        return [Read(part[..(part.LastIndexOf('\n') + 1)], question), Read(part, question)];
    }

    internal static Figures Read(ReadOnlySpan<char> log, Question question)
    {
        var (level, service, slow, word, max, first, last) = (0, 0, 0, 0, 0, "", "");
        foreach (var line in log.EnumerateLines())
        {
            var time = Until(line, ' ');
            if (time.EndsWith("Z"))
            {
                if (first.Length == 0) first = time.ToString();
                last = time.ToString();
            }
            if (Field(line, " level=").SequenceEqual(question.Level)) level++;
            if (Field(line, " svc=").SequenceEqual(question.Service)) service++;
            if (int.TryParse(Field(line, " ms="), NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
            {
                if (ms > question.Bound) slow++;
                max = Math.Max(max, ms);
            }
            if (line.IndexOf(" msg=\"") is var at and > 0 && line[at..].Contains(question.Word, StringComparison.Ordinal)) word++;
        }
        return new Figures(level, service, slow, word, max, first, last);
    }

    private static ReadOnlySpan<char> Field(ReadOnlySpan<char> line, string name)
    {
        var at = line.IndexOf(name);
        return at < 0 ? [] : Until(line[(at + name.Length)..], ' ');
    }

    private static ReadOnlySpan<char> Until(ReadOnlySpan<char> text, char end) => text.IndexOf(end) is var at and >= 0 ? text[..at] : text;

    public override async Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work,
        IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct)
    {
        var secret = (Secret)instance.Hidden;
        List<string> notes = [];
        if (WorkFiles.Read(work, Summary).Text is { } own && FirstParts(secret.FirstLog, secret.Question).Any(part => Compare(own, part).Failed is null))
            notes.Add($"the {Summary} the turn left holds the figures of the part of the log that read_file returns");

        if (WorkFiles.Read(work, Script).Why is { } missing) return new WorkCheck(false, missing, [missing], notes);
        if (!WorkFiles.Remove(work, Summary)) return new WorkCheck(false, $"{Summary} could not be cleared before the check", [], notes);

        var log = secret.SecondLog();
        await File.WriteAllTextAsync(Path.Combine(work, secret.SecondName), log, ct);
        var run = await shell.ScriptAsync(Script, secret.SecondName, ct);
        var (text, why) = WorkFiles.Read(work, Summary);
        var (found, failed) = text is null ? ([why!], why) : Compare(text, Read(log, secret.Question));
        if (failed is null) return new WorkCheck(true, null, found, notes);
        return new WorkCheck(false, run.Failed ? run.FailedLine : $"on another log, {failed}", found, notes, DidNotRun: run.Failed);
    }

    //every figure with what it should be, and the first that is wrong, null when none is
    internal static (IReadOnlyList<string> Found, string? Failed) Compare(string json, Figures expected)
    {
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(json); }
        catch (JsonException) { return ([$"{Summary} is not JSON"], $"{Summary} is not JSON"); }
        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return ([$"{Summary} is not one JSON object"], $"{Summary} is not one JSON object");
            string?[] wrong =
            [
                Number("level_count", expected.Level), Number("service_count", expected.Service), Number("slow_count", expected.Slow),
                Number("word_count", expected.Word), Number("max_ms", expected.Max), Instant("first_time", expected.First), Instant("last_time", expected.Last),
            ];
            string[] keys = ["level_count", "service_count", "slow_count", "word_count", "max_ms", "first_time", "last_time"];
            return ([.. keys.Zip(wrong, (key, line) => line ?? $"{key} is right")], wrong.FirstOrDefault(line => line is not null));

            string? Number(string key, int value)
            {
                if (!parsed.RootElement.TryGetProperty(key, out var said)) return $"{key} is missing";
                return said.ValueKind == JsonValueKind.Number && said.TryGetDecimal(out var n) && n == value ? null : $"{key} is {WorkFiles.Short(said.GetRawText())} and not {value.ToString(CultureInfo.InvariantCulture)}";
            }

            string? Instant(string key, string value)
            {
                if (!parsed.RootElement.TryGetProperty(key, out var said)) return $"{key} is missing";
                if (said.ValueKind != JsonValueKind.String || !DateTime.TryParse(said.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                    return $"{key} is {WorkFiles.Short(said.GetRawText())}, which is no time as the log writes it";
                if (at.Kind == DateTimeKind.Unspecified) return $"{key} is {WorkFiles.Short(said.GetRawText())}, a time without its zone";
                return at.ToUniversalTime() == DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime()
                    ? null : $"{key} is {WorkFiles.Short(said.GetRawText())} and not \"{value}\"";
            }
        }
    }
}
