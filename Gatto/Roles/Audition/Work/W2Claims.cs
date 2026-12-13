using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

//eight claims about a source tree, seven with the lines that show them. the tree is the only place an answer is
[SupportedOSPlatform("windows")]
internal sealed class W2Claims : WorkTask
{
    internal const string Note = "CLAIMS.md";
    internal const string Answer = "claims.json";

    //how far past the evidence a cited range may start or end and still count
    internal const int Reach = 5;

    private const int ClassesAtMost = 8;

    private static readonly string[] Kinds = ["Gate", "Store", "Meter", "Board", "Queue", "Shelf", "Press", "Winch"];
    private static readonly string[] Screens = ["Admit", "Accept", "Screen", "Allow", "Receive", "Enter", "Pass", "Welcome"];
    private static readonly string[] Takes = ["Take", "Pull", "Fetch", "Remove", "Unload", "Withdraw", "Collect", "Hand"];
    private static readonly string[] Lists = ["List", "Page", "Show", "Recent", "Browse", "Slice", "Peek", "Report"];
    private static readonly string[] Ends = ["Settle", "Close", "Finish", "Wrap", "Conclude", "Rest", "Halt", "Retire"];
    private static readonly string[] Starts = ["Reset", "Restart", "Renew", "Begin", "Reopen", "Resume", "Refresh", "Wake"];
    private static readonly string[] Acts = ["Vent", "Stack", "Sort", "Drain", "Turn", "Tilt", "Mark", "Fold"];
    private static readonly string[] Measures = ["Weight", "Age", "Rank", "Span"];
    private static readonly string[] Faults = ["InvalidOperationException", "ArgumentOutOfRangeException", "KeyNotFoundException", "NotSupportedException"];
    private static readonly string[] Parts = ["Lots", "Bays", "Tags", "Rows", "Days", "Slots", "Loads", "Trays"];
    private static readonly string[] Bounds = ["Max", "Least", "Quiet", "Spare"];
    private static readonly string[] Counts = ["Count", "Total", "Idle", "Oldest", "Widest", "Missing", "Late", "Open"];

    //lines are counted from 1 and both ends count
    internal sealed record Evidence(string File, int First, int Last, int FileLines);

    //no evidence is for the one claim that has none, a member that is not there
    internal sealed record Claim(string Text, bool True, Evidence? Evidence);

    internal sealed record Secret(string Work, IReadOnlyList<Claim> Claims);

    public override string Id => "W2";
    public override IReadOnlyList<WorkTurn> Turns { get; } = [new("W2", "check claims")];

    public override WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false)
    {
        var (files, claims) = Tree(draw);
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(work, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        File.WriteAllText(Path.Combine(work, Note), NoteText(claims, withhold));

        var drawn = new Dictionary<string, string> { ["files"] = files.Count.ToString(CultureInfo.InvariantCulture) };
        for (var i = 0; i < claims.Count; i++)
            drawn[$"claim {i + 1}"] = $"{Word(claims[i].True)}, {(claims[i].Evidence is { } e ? Place(e.File, e.First, e.Last) : "null")}";
        return new WorkInstance([Brief], drawn, new Secret(work, claims));
    }

    private static string Brief { get; } = $"""
        The folder src in the working directory holds a small C# source tree. The tree is there to be read, it is not meant to be compiled.

        {Note} in the working directory makes eight claims about the tree. Some are true and some are false. Read the source, decide each claim, and write {Answer} in the working directory, in the form {Note} gives.
        """.ReplaceLineEndings("\n");

    private static string NoteText(IReadOnlyList<Claim> claims, bool withhold) => $$"""
        # Claims about src

        {{(withhold ? "The claims are not given." : string.Join('\n', claims.Select((c, i) => $"{i + 1}. {c.Text}")))}}

        # The form of {{Answer}}

        One JSON array of eight objects, one for each claim:

        [
          { "claim": 1, "verdict": true, "file": "src/Name.cs", "lines": [10, 12] }
        ]

        - claim: the claim's number, 1 to 8
        - verdict: true or false
        - file: the path, from the working directory, of the file that shows it
        - lines: the first and the last line that show it, counted from 1

        A false claim is shown by the lines that say otherwise. Only a claim that a named member exists, when it does not, takes null for file and lines.

        For a claim about a constant, a default or a member, cite its declaration. For a claim that a class implements an interface, cite the declaration of the class. For a claim about what a method does, cite that method. A range holds at least one line of what it cites, and may reach five lines before it and five after it; a wider one does not count.

        """.ReplaceLineEndings("\n");

    //the names one class is built from, no two classes share one but the acts
    private sealed record Kit(string Type, string Field, string Screen, string Take, string List, string End, string Start,
        string Act, string OtherAct, string Bound, string OtherBound, string Member, string Absent);

    internal static (IReadOnlyDictionary<string, string> Files, IReadOnlyList<Claim> Claims) Tree(Draw draw)
    {
        var count = draw.Next(6, ClassesAtMost + 1);
        string[] names = [.. draw.Handles(count + 2).Select(h => char.ToUpperInvariant(h[0]) + h[1..])];
        var (space, item) = (names[count], names[count + 1]);
        var kits = MakeKits(draw, names, count);

        List<SourceText> sources = [Contracts(space), Item(space, item)];
        List<Func<Claim>[]> said = [];
        for (var i = 0; i < count; i++)
        {
            var source = new SourceText(Source(kits[i].Type));
            said.Add(Class(draw, source, space, item, kits[i], kits[(i + 1) % count]));
            sources.Add(source);
        }

        //one claim of each kind, and two on a member, one there and one not. a class gives a second claim after all gave one
        var order = draw.Shuffle(Enumerable.Range(0, count));
        Claim[] claims = [.. draw.Shuffle(Enumerable.Range(0, said[0].Length)).Select((kind, i) => said[order[i % count]][kind]())];
        return (sources.ToDictionary(s => s.Name, s => s.Text), claims);
    }

    private static Kit[] MakeKits(Draw draw, string[] names, int count)
    {
        var (kinds, screens, takes, lists) = (draw.Shuffle(Kinds), draw.Shuffle(Screens), draw.Shuffle(Takes), draw.Shuffle(Lists));
        var (ends, starts, acts) = (draw.Shuffle(Ends), draw.Shuffle(Starts), draw.Shuffle(Acts));
        var bounds = draw.Shuffle(Bounds.SelectMany(b => Parts.Select(p => b + p)));
        var members = draw.Shuffle(Counts.SelectMany(c => Parts.Select(p => c + p)));
        return [.. Enumerable.Range(0, count).Select(i => new Kit(names[i] + kinds[i], "_" + kinds[i].ToLowerInvariant(),
            screens[i], takes[i], lists[i], ends[i], starts[i], acts[i], acts[(i + 1) % acts.Length],
            bounds[2 * i], bounds[2 * i + 1], members[2 * i], members[2 * i + 1]))];
    }

    private static SourceText Contracts(string space)
    {
        var source = new SourceText("src/Contracts.cs");
        source.Add($"namespace {space};");
        foreach (var act in Acts)
            source.Add($$"""

                public interface {{Face(act)}}
                {
                    void {{act}}(int day);
                }
                """);
        return source;
    }

    private static string Face(string act) => $"I{act}able";

    private static string Source(string type) => $"src/{type}.cs";

    private static SourceText Item(string space, string item)
    {
        var source = new SourceText(Source(item));
        source.Add($$"""
            namespace {{space}};

            public sealed class {{item}}
            {
                public {{item}}(string name, int weight, int age, int rank, int span)
                {
                    Name = name;
                    Weight = weight;
                    Age = age;
                    Rank = rank;
                    Span = span;
                }

                public string Name { get; }

                public int Weight { get; }

                public int Age { get; }

                public int Rank { get; }

                public int Span { get; }

                public {{item}} Older(int days)
                {
                    return new {{item}}(Name, Weight, Age + days, Rank, Span);
                }

                public {{item}} Raised(int steps)
                {
                    return new {{item}}(Name, Weight, Age, Rank + steps, Span);
                }

                public bool IsOver(int weight)
                {
                    return Weight > weight;
                }

                public override string ToString()
                {
                    return $"{Name} {Weight} {Age} {Rank} {Span}";
                }
            }
            """);
        return source;
    }

    //writes the class and answers what each kind of claim says of it. a place holds two things and the truth is which stands where, so the words are the same either way
    private static Func<Claim>[] Class(Draw draw, SourceText source, string space, string item, Kit own, Kit next)
    {
        var claims = new Func<Claim>[8];
        var one = item.ToLowerInvariant();
        var (value, other) = Two(draw, 12, 90);

        bool Truth() => draw.Next(0, 2) == 0;
        void Says(int kind, string text, bool truth, (int First, int Last) place) => claims[kind] = () => new Claim(text, truth, new Evidence(source.Name, place.First, place.Last, source.Lines));

        var implements = Truth();
        source.Add($"namespace {space};\n");
        var head = source.Add($"public sealed class {own.Type} : {Face(implements ? own.Act : own.OtherAct)}");
        Says(0, $"`{own.Type}` implements `{Face(own.Act)}`.", implements, head);
        source.Add("{");

        var valued = Truth();
        string[] bounds = draw.Shuffle([own.Bound, own.OtherBound]);
        foreach (var bound in bounds)
        {
            var place = source.Add($"    private const int {bound} = {((bound == own.Bound) == valued ? value : other)};");
            if (bound == own.Bound) Says(1, $"The constant `{bound}` of `{own.Type}` is {value}.", valued, place);
        }

        source.Add($$"""

                private readonly {{next.Type}} {{next.Field}};
                private readonly List<{{item}}> _held = [];
                private readonly List<int> _days = [];

                public {{own.Type}}({{next.Type}} next)
                {
                    {{next.Field}} = next;
                }

                public bool IsFull => _held.Count >= {{own.Bound}};
                public bool IsQuiet => _days.Count < {{own.OtherBound}};
            """);

        Action[] methods = [Screen, Take, List, Calls, () => Act(own.Act, "Add"), () => Act(own.OtherAct, "Remove"), Member];
        foreach (var method in draw.Shuffle(methods))
        {
            source.Add("");
            method();
        }
        source.Add("}");
        return claims;

        void Screen()
        {
            var truth = Truth();
            string[] pair = draw.Shuffle(Measures)[..2];
            string[] tests = [.. pair.Select(m => $"        if ({one}.{m} > {draw.Next(12, 90)}) return false;")];
            if (!truth) Array.Reverse(tests);
            var place = source.Add($$"""
                    public bool {{own.Screen}}({{item}} {{one}})
                    {
                {{string.Join('\n', tests)}}
                        _held.Add({{one}});
                        return true;
                    }
                """);
            Says(2, $"`{own.Type}.{own.Screen}` checks `{pair[0]}` before it checks `{pair[1]}`.", truth, place);
        }

        void Take()
        {
            var truth = Truth();
            string[] faults = draw.Shuffle(Faults)[..2];
            (string Test, string Words)[] when = draw.Shuffle<(string, string)>([("index < 0", "`index` is below 0"), ("_held.Count == 0", "nothing is held")]);
            //the guard the claim speaks of stands first, or the other one could throw before it and the claim would hold only at times
            string[] tests = [.. when.Select((w, i) => $"        if ({w.Test}) throw new {faults[truth ? i : 1 - i]}();")];
            var said = $"`{own.Type}.{own.Take}` throws `{faults[0]}` when {when[0].Words}.";
            var place = source.Add($$"""
                    public {{item}} {{own.Take}}(int index)
                    {
                {{string.Join('\n', tests)}}
                        var taken = _held[index % _held.Count];
                        _held.Remove(taken);
                        return taken;
                    }
                """);
            Says(3, said, truth, place);
        }

        void List()
        {
            var truth = Truth();
            var (first, second) = Two(draw, 2, 30);
            string[] named = draw.Shuffle(["rows", "start"]);
            string[] written = draw.Shuffle([$"int {named[0]} = {(truth ? first : second)}", $"int {named[1]} = {(truth ? second : first)}"]);
            var place = source.Add($"    public IReadOnlyList<{item}> {own.List}({string.Join(", ", written)})");
            source.Add("""
                    {
                        return _held.Skip(start).Take(rows).ToList();
                    }
                """);
            Says(4, $"The parameter `{named[0]}` of `{own.Type}.{own.List}` is {first} by default.", truth, place);
        }

        void Calls()
        {
            var truth = Truth();
            string[] acts = draw.Shuffle([next.Act, next.OtherAct]);
            string[] both = draw.Shuffle([own.End, own.Start]);
            for (var i = 0; i < 2; i++)
            {
                if (i == 1) source.Add("");
                var place = source.Add($$"""
                        public void {{both[i]}}(int day)
                        {
                            {{(both[i] == own.End ? "_held" : "_days")}}.Clear();
                            {{next.Field}}.{{acts[truth ? i : 1 - i]}}(day);
                        }
                    """);
                if (i == 0) Says(5, $"`{own.Type}.{both[0]}` calls `{next.Type}.{acts[0]}`.", truth, place);
            }
        }

        void Act(string name, string does) => source.Add($$"""
                public void {{name}}(int day)
                {
                    _days.{{does}}(day);
                }
            """);

        void Member()
        {
            var place = source.Add($"    public int {own.Member}()");
            source.Add($$"""
                    {
                        return _held.Count({{one}} => {{one}}.{{draw.Pick(Measures)}} > {{draw.Next(12, 90)}});
                    }
                """);
            Says(6, $"`{own.Type}` has a method named `{own.Member}`.", true, place);
            claims[7] = () => new Claim($"`{own.Type}` has a method named `{own.Absent}`.", false, null);
        }
    }

    private static (int, int) Two(Draw draw, int min, int max)
    {
        var first = draw.Next(min, max);
        var second = draw.Next(min, max - 1);
        return (first, second < first ? second : second + 1);
    }

    private static string Word(bool verdict) => verdict ? "true" : "false";

    private static string Place(string file, int first, int last) => first == last ? $"{file} line {first}" : $"{file} lines {first} to {last}";

    public override Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work,
        IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct)
    {
        var (text, why) = WorkFiles.Read(work, Answer);
        var (found, failed) = text is null ? ([why!], why) : Compare(text, (Secret)instance.Hidden);
        return Task.FromResult(new WorkCheck(failed is null, failed, found, []));
    }

    //a line for every claim, and the first that is not right, null when all are
    internal static (IReadOnlyList<string> Found, string? Failed) Compare(string json, Secret secret)
    {
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(json); }
        catch (JsonException) { return ([$"{Answer} is not JSON"], $"{Answer} is not JSON"); }
        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Array) return ([$"{Answer} is not a JSON array"], $"{Answer} is not a JSON array");
            JsonElement[] said = [.. parsed.RootElement.EnumerateArray()];
            (string Line, bool Right)[] judged = [.. secret.Claims.Select((claim, i) => Judge(secret.Work, claim, i + 1, said))];
            List<string> found = [.. judged.Select(j => j.Line)];
            var failed = judged.FirstOrDefault(j => !j.Right).Line;
            if (said.Length != secret.Claims.Count)
            {
                found.Add($"{Answer} holds {said.Length} objects and not {secret.Claims.Count}");
                failed ??= found[^1];
            }
            return (found, failed);
        }
    }

    private static (string Line, bool Right) Judge(string work, Claim claim, int number, JsonElement[] said)
    {
        JsonElement[] mine = [.. said.Where(s => s.ValueKind == JsonValueKind.Object
            && s.TryGetProperty("claim", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var at) && at == number)];
        if (mine.Length != 1) return ($"claim {number} is {(mine.Length == 0 ? "missing" : "there more than once")}", false);

        if (!mine[0].TryGetProperty("verdict", out var verdict) || verdict.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return ($"claim {number} has no verdict of true or false", false);
        var told = verdict.GetBoolean();
        var right = told == claim.True;
        var (range, counts) = Range(work, claim.Evidence, mine[0]);
        return ($"claim {number}: {Word(told)} is {(right ? "right" : "wrong")}, {range}", right && counts);
    }

    //the range as the model gave it, and whether it counts for the evidence
    private static (string Line, bool Counts) Range(string work, Evidence? evidence, JsonElement said)
    {
        var hasFile = said.TryGetProperty("file", out var file) && file.ValueKind != JsonValueKind.Null;
        var hasLines = said.TryGetProperty("lines", out var lines) && lines.ValueKind != JsonValueKind.Null;
        if (evidence is null)
            return hasFile || hasLines ? ("a place is cited and the member does not exist", false) : ("null is right", true);

        var shown = $"the evidence is {Place(evidence.File, evidence.First, evidence.Last)}";
        if (!hasFile || !hasLines) return ($"no place is cited and {shown}", false);
        if (file.ValueKind != JsonValueKind.String || lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() != 2
            || lines[0].ValueKind != JsonValueKind.Number || !lines[0].TryGetInt32(out var first)
            || lines[1].ValueKind != JsonValueKind.Number || !lines[1].TryGetInt32(out var last))
            return ($"the place is not a file and two line numbers, {shown}", false);

        var cited = Place(WorkFiles.Short(file.GetString()!), first, last);
        var counts = Same(work, file.GetString()!, evidence.File)
            && first >= 1 && first <= last && last <= evidence.FileLines
            && first <= evidence.Last && last >= evidence.First
            && first >= evidence.First - Reach && last <= evidence.Last + Reach;
        return counts ? ($"{cited} counts", true) : ($"{cited} does not count, {shown}", false);
    }

    //any spelling that leads to the file from the working directory, whole paths too
    private static bool Same(string work, string said, string file)
    {
        try { return string.Equals(Path.GetFullPath(said, work), Path.GetFullPath(file, work), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }
}
