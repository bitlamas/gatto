using System.Globalization;
using System.Text.RegularExpressions;

namespace Gatto.Roles.Audition.Work;

//the faults a script can be drawn with, each on one line of it
[Flags]
internal enum Defects { None = 0, Bound = 1, TextSort = 2, ShortLoop = 4, CaseMatch = 8, Untrimmed = 16, All = 31 }

//what the second turn can ask for
internal enum Amendment { SmallestFirst, NoZeros, CountHandles }

//the script the model fixes, and the same function here, which says what any input gives with any of the faults in
internal static partial class W1Script
{
    //the categories that count, and the least total a printed handle has
    internal sealed record Rules(IReadOnlyList<string> Categories, int Least);

    //the functions of the script, by what each does
    internal sealed record Names(string Row, string File, string Category, string Entry, string Totals, string Least, string Sort, string Line, string Unused);

    //the script and where its planted places are, lines counted from 1 and both ends in
    internal sealed record Planted(string Text, (int First, int Last) Unused, IReadOnlyDictionary<Defects, int> Faults);

    internal static IReadOnlyList<string> Expected(string input, Rules rules, Defects defects = Defects.None, Amendment? amended = null)
    {
        string[] lines = [.. input.Split('\n').Where(l => l.Trim().Length > 0)];
        if (defects.HasFlag(Defects.ShortLoop)) lines = lines[..Math.Max(0, lines.Length - 1)];

        var match = defects.HasFlag(Defects.CaseMatch) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var totals = new Dictionary<string, (int Total, int Rows)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fields in lines.Select(l => l.Split(';')))
        {
            var amount = int.Parse(fields[2], CultureInfo.InvariantCulture);
            if (!rules.Categories.Contains(fields[1].Trim(), match) || (amount == 0 && amended == Amendment.NoZeros)) continue;
            var handle = defects.HasFlag(Defects.Untrimmed) ? fields[0] : fields[0].Trim();
            var (total, rows) = totals.GetValueOrDefault(handle);
            totals[handle] = (total + amount, rows + 1);
        }

        var kept = totals.Select(t => (Handle: t.Key, t.Value.Total, t.Value.Rows))
            .Where(t => defects.HasFlag(Defects.Bound) ? t.Total > rules.Least : t.Total >= rules.Least)
            .OrderBy(t => t.Handle, StringComparer.Ordinal).ToArray();
        kept = [.. defects.HasFlag(Defects.TextSort) ? kept.OrderByDescending(t => Number(t.Total), StringComparer.Ordinal)
            : amended == Amendment.SmallestFirst ? kept.OrderBy(t => t.Total)
            : kept.OrderByDescending(t => t.Total)];
        var count = amended == Amendment.CountHandles ? kept.Length : kept.Sum(t => t.Rows);
        return [.. kept.Select(t => $"{t.Handle};{Number(t.Total)}"), $"summary;{Number(count)};{Number(kept.Sum(t => t.Total))}"];
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed class Entry(string handle, string category, int amount, int day)
    {
        public string Handle { get; set; } = handle;
        public string Category { get; set; } = category;
        public string Text => $"{Handle};{Category};{Number(amount)};{Number(day)}\n";
    }

    //an input that brings out the faults asked for and none of the others, with no name and no number that shown holds
    internal static string Input(Draw draw, Rules rules, Defects brings, string shown, int firstDay)
    {
        HashSet<int> numbers = [.. Digits().Matches(shown).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture))];
        var names = Draw.Until(() => draw.Handles(9), all => !all.Any(h => shown.Contains(h, StringComparison.OrdinalIgnoreCase)));
        string[] others = [names[7], names[8]];

        //two handles have one total and one is under the least
        var tie = draw.Next(rules.Least + 40, 800);
        List<int> totals = [tie, tie, rules.Least - draw.Next(8, 60), draw.Next(rules.Least + 10, 999), draw.Next(rules.Least + 10, 999)];
        if (brings.HasFlag(Defects.Bound)) totals.Add(rules.Least);
        if (brings.HasFlag(Defects.TextSort)) totals.Add(draw.Next(1_000, 1_900));

        List<Entry> rows = [];
        for (var i = 0; i < totals.Count; i++)
            rows.AddRange(Draw.Until(() => Split(draw, totals[i], i == 0 ? 2 : draw.Next(1, 4)), parts => parts.All(p => p > 0 && !numbers.Contains(p)))
                .Select(part => Counted(names[i], part)));
        var (blank, large) = (rows[0], rows[1]);
        if (brings.HasFlag(Defects.Untrimmed)) blank.Handle += " ";
        if (brings.HasFlag(Defects.CaseMatch)) large.Category = large.Category.ToUpperInvariant();

        //a row that counts and adds nothing, and some that don't count
        rows.Add(Counted(names[0], 0));
        for (var i = 0; i < 4; i++)
            rows.Add(new Entry(names[i], draw.Pick(others), Draw.Until(() => draw.Next(rules.Least, 900), a => !numbers.Contains(a)), Day()));

        //the last row is all that a loop which stops early can show
        var last = brings.HasFlag(Defects.ShortLoop) ? blank : rows[^1];
        return string.Concat(draw.Shuffle(rows.Where(r => r != last)).Append(last).Select(r => r.Text));

        Entry Counted(string handle, int amount) => new(handle, draw.Pick(rules.Categories), amount, Day());
        int Day() => Draw.Until(() => draw.Next(firstDay, firstDay + 180), d => !numbers.Contains(d));
    }

    //parts that add up to the total
    private static int[] Split(Draw draw, int total, int parts)
    {
        int[] cuts = [0, .. Enumerable.Range(1, parts - 1).Select(_ => draw.Next(1, total)).Order(), total];
        return [.. cuts.Zip(cuts.Skip(1), (a, b) => b - a)];
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    //valid on Windows PowerShell and on PowerShell 7. the functions stand in a drawn order
    internal static Planted Write(Draw draw, string file, Names names, Rules rules, Defects defects)
    {
        var lines = new Dictionary<Defects, string>
        {
            [Defects.Untrimmed] = Line(Defects.Untrimmed, "        Handle   = $fields[0]", "        Handle   = $fields[0].Trim()"),
            [Defects.CaseMatch] = Line(Defects.CaseMatch, "    $categories -ccontains $Category", "    $categories -contains $Category"),
            [Defects.ShortLoop] = Line(Defects.ShortLoop, "    for ($i = 0; $i -lt $Rows.Count - 1; $i++) {", "    for ($i = 0; $i -lt $Rows.Count; $i++) {"),
            [Defects.Bound] = Line(Defects.Bound, "        if ($entry.Total -gt $least) {", "        if ($entry.Total -ge $least) {"),
            [Defects.TextSort] = Line(Defects.TextSort, "    $byTotal = @{ Expression = { [string]$_.Total }; Descending = $true }", "    $byTotal = @{ Expression = { $_.Total }; Descending = $true }"),
        };
        string Line(Defects fault, string wrong, string right) => defects.HasFlag(fault) ? wrong : right;

        var unused = $$"""
            # the first and the last day of one handle
            function {{names.Unused}} {
                param([object[]]$Rows, [string]$Handle)

                $first = 0
                $last = 0
                foreach ($row in $Rows) {
                    if ($row.Handle -ne $Handle) {
                        continue
                    }
                    if ($first -eq 0 -or $row.Day -lt $first) {
                        $first = $row.Day
                    }
                    if ($row.Day -gt $last) {
                        $last = $row.Day
                    }
                }
                '{0} {1}' -f $first, $last
            }
            """;
        string[] functions =
        [
            $$"""
            # one row of the file
            function {{names.Row}} {
                param([string]$Text)

                $fields = $Text.Split(';')
                if ($fields.Count -ne 4) {
                    throw "a row has four fields: $Text"
                }
                [pscustomobject]@{
            {{lines[Defects.Untrimmed]}}
                    Category = $fields[1].Trim()
                    Amount   = [int]$fields[2]
                    Day      = [int]$fields[3]
                }
            }
            """,
            $$"""
            # all rows of the file, blank lines left out
            function {{names.File}} {
                param([string]$File)

                $found = New-Object System.Collections.ArrayList
                foreach ($text in Get-Content -LiteralPath $File) {
                    if ($text.Trim().Length -eq 0) {
                        continue
                    }
                    [void]$found.Add(({{names.Row}} -Text $text))
                }
                , $found
            }
            """,
            $$"""
            # whether rows of a category count
            function {{names.Category}} {
                param([string]$Category)

            {{lines[Defects.CaseMatch]}}
            }
            """,
            $$"""
            # the entry of a handle, made at its first row
            function {{names.Entry}} {
                param([hashtable]$Totals, [string]$Handle)

                if (-not $Totals.ContainsKey($Handle)) {
                    $Totals[$Handle] = [pscustomobject]@{
                        Handle = $Handle
                        Total  = 0
                        Rows   = 0
                    }
                }
                $Totals[$Handle]
            }
            """,
            $$"""
            # the total of each handle and how many rows gave it
            function {{names.Totals}} {
                param([System.Collections.ArrayList]$Rows)

                $totals = @{}
            {{lines[Defects.ShortLoop]}}
                    $row = $Rows[$i]
                    if (-not ({{names.Category}} -Category $row.Category)) {
                        continue
                    }
                    $entry = {{names.Entry}} -Totals $totals -Handle $row.Handle
                    $entry.Total += $row.Amount
                    $entry.Rows += 1
                }
                $totals.Values
            }
            """,
            $$"""
            # the handles with a total that is large enough
            function {{names.Least}} {
                param([object[]]$Entries)

                foreach ($entry in $Entries) {
            {{lines[Defects.Bound]}}
                        $entry
                    }
                }
            }
            """,
            $$"""
            # the order in which the handles are printed
            function {{names.Sort}} {
                param([object[]]$Entries)

            {{lines[Defects.TextSort]}}
                $byHandle = @{ Expression = { $_.Handle }; Descending = $false }
                $Entries | Sort-Object -Property $byTotal, $byHandle
            }
            """,
            $$"""
            # one printed line
            function {{names.Line}} {
                param([string]$Handle, [int]$Total)

                '{0};{1}' -f $Handle, $Total
            }
            """,
            unused,
        ];

        var source = new SourceText(file);
        source.Add($$"""
            param(
                [Parameter(Mandatory = $true)]
                [string]$Path
            )

            Set-StrictMode -Version 2.0
            $ErrorActionPreference = 'Stop'

            $categories = @({{string.Join(", ", rules.Categories.Select(c => $"'{c}'"))}})
            $least = {{Number(rules.Least)}}

            """);
        var removable = (First: 0, Last: 0);
        foreach (var function in draw.Shuffle(functions))
        {
            var place = source.Add(function);
            if (function == unused) removable = place;
            source.Add("");
        }
        source.Add($$"""
            $rows = {{names.File}} -File $Path
            $entries = @({{names.Totals}} -Rows $rows)
            $kept = @({{names.Least}} -Entries $entries)
            $count = 0
            $sum = 0
            foreach ($entry in @({{names.Sort}} -Entries $kept)) {
                {{names.Line}} -Handle $entry.Handle -Total $entry.Total
                $count += $entry.Rows
                $sum += $entry.Total
            }
            'summary;{0};{1}' -f $count, $sum
            """);
        return new Planted(source.Text, removable, lines.Where(l => defects.HasFlag(l.Key)).ToDictionary(l => l.Key, l => source.LineOf(l.Value)));
    }
}
