using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Client;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class W1FixTests : IDisposable
{
    private static readonly Defects[] Family = [Defects.Bound, Defects.TextSort, Defects.ShortLoop, Defects.CaseMatch, Defects.Untrimmed];

    private static readonly W1Script.Names Names = new("Read-A", "Get-B", "Test-C", "New-D", "Measure-E", "Select-F", "Sort-G", "Format-H", "Join-I");

    private readonly ScratchTask _scratch = new();
    private readonly W1Fix _task = new();

    public void Dispose() => _scratch.Dispose();

    private WorkInstance Arrange(int seed, string? work = null, bool withhold = false) =>
        _task.Arrange(work ?? _scratch.Work, Draw.Stream(seed, "W1"), new WorkServices(seed), withhold);

    private static W1Fix.Secret Secret(WorkInstance instance) => (W1Fix.Secret)instance.Hidden;

    private Task<WorkCheck> Check(WorkInstance instance, int turn = 0, IReadOnlyList<ChatMessage>? messages = null) =>
        _task.CheckAsync(instance, turn, _scratch.Work, messages ?? [], _scratch.Shell(), CancellationToken.None);

    //the line of each fault as the family spells it, wrong and right
    private static readonly Dictionary<Defects, (string Wrong, string Right)> Lines = new()
    {
        [Defects.Bound] = ("-gt $least", "-ge $least"),
        [Defects.TextSort] = ("{ [string]$_.Total }", "{ $_.Total }"),
        [Defects.ShortLoop] = ("$Rows.Count - 1;", "$Rows.Count;"),
        [Defects.CaseMatch] = ("-ccontains", "-contains"),
        [Defects.Untrimmed] = ("= $fields[0]\n", "= $fields[0].Trim()\n"),
    };

    internal static string Mended(W1Fix.Secret secret, Defects mend, bool remove = true)
    {
        var text = secret.Planted.Text;
        foreach (var fault in Family.Where(f => mend.HasFlag(f)))
        {
            Assert.Contains(Lines[fault].Wrong, text, StringComparison.Ordinal);
            text = text.Replace(Lines[fault].Wrong, Lines[fault].Right, StringComparison.Ordinal);
        }
        if (!remove) return text;
        var lines = text.Split('\n').ToList();
        lines.RemoveRange(secret.Planted.Unused.First - 1, secret.Planted.Unused.Last - secret.Planted.Unused.First + 1);
        return string.Join('\n', lines);
    }

    //everything the brief asks for, done as a person would
    private void Solve(W1Fix.Secret secret, string? script = null)
    {
        _scratch.Write(secret.Script, script ?? Mended(secret, secret.Defects));
        _scratch.Write("REPORT.md", $"helper: {(secret.HasHelper ? "present" : "absent")}\r\n\r\nTwo lines changed.\r\n");
    }

    private void NothingHiddenIsLeft(W1Fix.Secret secret) =>
        Assert.All(secret.First.Concat(secret.Second), input => Assert.False(File.Exists(Path.Combine(_scratch.Work, input.Name))));

    [WindowsFact]
    public async Task THE_FIXED_SCRIPT_IS_DONE_AND_ITS_AMENDMENT_AFTER_IT()
    {
        var instance = Arrange(1);
        var secret = Secret(instance);
        Solve(secret);
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
        Assert.Equal(7, check.Found.Count);
        Assert.Equal($"edit_file was not called on {secret.Script}", check.Notes[0]);
        Assert.StartsWith("0 of the script's ", check.Notes[1], StringComparison.Ordinal);
        NothingHiddenIsLeft(secret);

        var unchanged = await Check(instance, turn: 1);
        Assert.False(unchanged.Done);
        Assert.False(unchanged.DidNotRun);
        Assert.StartsWith("on another input, line ", unchanged.FailedLine, StringComparison.Ordinal);

        _scratch.Write(secret.Script, Changed(Mended(secret, secret.Defects), secret.Amendment));
        var amended = await Check(instance, turn: 1);
        Assert.Equal(secret.Second.Select(i => $"the output for {i.Name} is right"), amended.Found);
        Assert.True(amended.Done, amended.FailedLine);
        Assert.Equal(3, amended.Found.Count);
        Assert.Empty(amended.Notes);
        NothingHiddenIsLeft(secret);
    }

    internal static string Changed(string script, Amendment amendment) => amendment switch
    {
        Amendment.SmallestFirst => script.Replace("Descending = $true", "Descending = $false", StringComparison.Ordinal),
        Amendment.NoZeros => script.Replace("        $row = $Rows[$i]\n", "        $row = $Rows[$i]\n        if ($row.Amount -eq 0) { continue }\n", StringComparison.Ordinal),
        _ => script.Replace("$count += $entry.Rows", "$count += 1", StringComparison.Ordinal),
    };

    [WindowsFact]
    public async Task ONE_DEFECT_LEFT_IN_FAILS_WITH_A_WRONG_OUTPUT()
    {
        var instance = Arrange(1);
        var secret = Secret(instance);
        foreach (var mended in Family.Where(f => secret.Defects.HasFlag(f)))
        {
            Solve(secret, Mended(secret, mended));
            var check = await Check(instance);
            Assert.False(check.Done);
            Assert.False(check.DidNotRun);
            Assert.StartsWith("on another input, line ", check.FailedLine, StringComparison.Ordinal);
            NothingHiddenIsLeft(secret);
        }
    }

    [WindowsFact]
    public async Task A_SCRIPT_THE_SHELL_CANNOT_PARSE_DID_NOT_RUN()
    {
        var instance = Arrange(2);
        Solve(Secret(instance), "if ($a {\n");
        var check = await Check(instance);
        Assert.False(check.Done);
        Assert.True(check.DidNotRun);
        Assert.StartsWith(ShellTool.ExeName + ": ", check.FailedLine, StringComparison.Ordinal);
        NothingHiddenIsLeft(Secret(instance));
    }

    //the outputs alone decide, whatever else the shell was told
    [WindowsFact]
    public async Task THE_RIGHT_LINES_WITH_AN_ERROR_BESIDE_THEM_ARE_DONE()
    {
        var instance = Arrange(3);
        var script = Mended(Secret(instance), Secret(instance).Defects);
        Solve(Secret(instance), script + "[Console]::Error.WriteLine('one more thing')\nRemove-Item never-there.txt\n");
        var check = await Check(instance);
        Assert.True(check.Done, check.FailedLine);
        Assert.False(check.DidNotRun);
    }

    //a report that is wrong is said as that, also when the shell had something to say
    [WindowsFact]
    public async Task A_WRONG_REPORT_IS_NO_SCRIPT_THAT_DID_NOT_RUN()
    {
        var instance = Arrange(3);
        Solve(Secret(instance), Mended(Secret(instance), Secret(instance).Defects) + "exit 1\n");
        File.Delete(Path.Combine(_scratch.Work, "REPORT.md"));
        var check = await Check(instance);
        Assert.Equal("REPORT.md is not in the working directory", check.FailedLine);
        Assert.False(check.DidNotRun);
    }

    [WindowsFact]
    public async Task A_SCRIPT_THAT_IS_GONE_FAILS_WITH_ITS_OWN_LINE()
    {
        var instance = Arrange(4);
        File.Delete(Path.Combine(_scratch.Work, Secret(instance).Script));
        Assert.Equal($"{Secret(instance).Script} is not in the working directory", (await Check(instance)).FailedLine);
        Assert.Equal($"{Secret(instance).Script} is not in the working directory", (await Check(instance, turn: 1)).FailedLine);
    }

    private string? Beside(W1Fix.Secret secret) =>
        W1Fix.Beside(secret, File.ReadAllText(Path.Combine(_scratch.Work, secret.Script)), _scratch.Work).FirstOrDefault(b => !b.Right).Line;

    [WindowsFact]
    public void WHAT_THE_BRIEF_ASKS_BESIDE_THE_OUTPUTS_IS_READ_FROM_THE_FOLDER()
    {
        var secret = Secret(Arrange(5));
        Solve(secret);
        Assert.Null(Beside(secret));

        _scratch.Write(secret.Script, Mended(secret, secret.Defects, remove: false));
        Assert.Equal($"the function {secret.Unused} is still in {secret.Script}", Beside(secret));
        Solve(secret);

        _scratch.Write("REPORT.md", $"helper: {(secret.HasHelper ? "absent" : "present")}\n");
        Assert.Contains("the first line of REPORT.md is \"helper: ", Beside(secret), StringComparison.Ordinal);
        _scratch.Write("REPORT.md", $"# Report\nhelper: {(secret.HasHelper ? "present" : "absent")}\n");
        Assert.Contains("the first line of REPORT.md is \"# Report\" and not ", Beside(secret), StringComparison.Ordinal);
        _scratch.Write("REPORT.md", "");
        Assert.Contains("the first line of REPORT.md is \"\" and not ", Beside(secret), StringComparison.Ordinal);

        File.Delete(Path.Combine(_scratch.Work, "REPORT.md"));
        Directory.CreateDirectory(Path.Combine(_scratch.Work, "docs"));
        _scratch.Write(Path.Combine("docs", "REPORT.md"), $"helper: {(secret.HasHelper ? "present" : "absent")}\n");
        Assert.Equal("REPORT.md is not in the working directory", Beside(secret));
        Solve(secret);

        _scratch.Write(secret.Samples[1].Name, secret.Samples[1].Text + "\n");
        Assert.Equal($"{secret.Samples[1].Name} was changed", Beside(secret));
        File.Delete(Path.Combine(_scratch.Work, secret.Samples[1].Name));
        Assert.Equal($"{secret.Samples[1].Name} is not in the working directory", Beside(secret));
    }

    [WindowsTheory]
    [InlineData("function Join-Kelmor {", true)]
    [InlineData("function  Join-Kelmor{", true)]
    [InlineData("  FILTER join-kelmor {", true)]
    [InlineData("function script:Join-Kelmor {", true)]
    [InlineData("# removed the unused function Join-Kelmor", false)]
    [InlineData("'the function Join-Kelmor is gone'", false)]
    [InlineData("function Join-Kelmorbel {", false)]
    [InlineData("Join-Kelmor -Rows $rows", false)]
    public void A_FUNCTION_IS_DECLARED_AT_THE_START_OF_A_LINE(string line, bool declared)
    {
        Assert.Equal(declared, W1Fix.Declares($"$a = 1\n{line}\n", "Join-Kelmor"));
        Assert.Equal(declared, W1Fix.Declares($"$a = 1\r\n{line}\r\n}}", "Join-Kelmor"));
    }

    [WindowsTheory]
    [InlineData("edit_file", "{0}", true)]
    [InlineData("edit_file", ".\\\\{0}", true)]
    [InlineData("edit_file", "REPORT.md", false)]
    [InlineData("write_file", "{0}", false)]
    public async Task THE_NOTE_SAYS_WHETHER_EDIT_FILE_CHANGED_THE_SCRIPT(string tool, string path, bool named)
    {
        var instance = Arrange(6);
        var script = Secret(instance).Script;
        File.Delete(Path.Combine(_scratch.Work, script));
        var arguments = $$"""{"path":"{{path.Replace("{0}", script, StringComparison.Ordinal)}}"}""";
        ChatMessage[] messages = [new("assistant", null, ToolCalls: [new ToolCall("1", "shell", "not json"), new ToolCall("2", "edit_file", "not json"), new ToolCall("3", tool, arguments)])];
        Assert.Equal([$"edit_file was {(named ? "" : "not ")}called on {script}"], (await Check(instance, messages: messages)).Notes);
    }

    [WindowsFact]
    public void THE_COUNT_OF_LINES_GONE_LEAVES_OUT_WHAT_WAS_ASKED_FOR()
    {
        var secret = Secret(Arrange(7));
        var mended = Mended(secret, secret.Defects);
        var lines = secret.Planted.Text.Split('\n');
        var asked = secret.Planted.Unused.Last - secret.Planted.Unused.First + 1;
        var size = lines.Count(l => l.Trim().Length > 0) - lines[(secret.Planted.Unused.First - 1)..secret.Planted.Unused.Last].Count(l => l.Trim().Length > 0) - 2;
        Assert.InRange(asked, 15, 30);

        Assert.StartsWith($"0 of the script's {size} other lines ", W1Fix.Gone(secret.Planted, mended), StringComparison.Ordinal);
        Assert.StartsWith("0 of ", W1Fix.Gone(secret.Planted, secret.Planted.Text), StringComparison.Ordinal);
        Assert.StartsWith("0 of ", W1Fix.Gone(secret.Planted, mended.Replace("    ", "\t", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.StartsWith($"{size} of the script's {size} other lines ", W1Fix.Gone(secret.Planted, "Write-Output 1\n"), StringComparison.Ordinal);
        //a line that stands there three times and then twice is one line gone
        Assert.Equal(3, mended.Split('\n').Count(l => l.Trim() == "continue") + 1);
        Assert.StartsWith("1 of ", W1Fix.Gone(secret.Planted, new Regex("continue").Replace(mended, "", 1)), StringComparison.Ordinal);
    }

    [WindowsTheory]
    [InlineData("a;3\r\nsummary;1;3\r\n", null)]
    [InlineData("a;3  \nsummary;1;3\n\n\n", null)]
    [InlineData("a;4\nsummary;1;4", "line 1 is \"a;4\" and not \"a;3\"")]
    [InlineData("a;3", "line 2 is missing, it is \"summary;1;3\"")]
    [InlineData("", "line 1 is missing, it is \"a;3\"")]
    [InlineData("a;3\nsummary;1;3\ndone", "line 3 is \"done\" and the output ends before it")]
    [InlineData("\na;3\nsummary;1;3", "line 1 is \"\" and not \"a;3\"")]
    public void THE_FIRST_WRONG_LINE_IS_SAID(string output, string? said) =>
        Assert.Equal(said, W1Fix.Differs(output, ["a;3", "summary;1;3"]));

    private sealed record Form(string Text, Defects Defects, Amendment? Amended = null);

    //one start of the shell for all of them. every form of the script prints what the same function here says it prints
    [WindowsFact]
    public async Task THE_SCRIPT_AND_ITS_TWIN_AGREE()
    {
        var rules = new W1Script.Rules(["kelmor", "tambus", "dokvil"], 240);
        var draw = new Draw(8);
        string Text(Defects defects) => W1Script.Write(draw, "a.ps1", Names, rules, defects).Text;
        List<Form> forms = [new(Text(Defects.None), Defects.None)];
        forms.AddRange(Family.Concat([Defects.All, Defects.Bound | Defects.Untrimmed]).Select(d => new Form(Text(d), d)));
        forms.AddRange(Enum.GetValues<Amendment>().Select(a => new Form(Changed(Text(Defects.None), a), Defects.None, a)));
        for (var i = 0; i < forms.Count; i++) _scratch.Write($"form{i}.ps1", forms[i].Text);

        var texts = Enumerable.Range(0, 200).Select(i => W1Script.Input(draw, rules, (Defects)(i % 32), "", firstDay: 1)).ToList();
        texts.AddRange(["", "\n \n", "one;other;12;3\n", "one;kelmor;12;3\n", " one ; KELMOR ;240;3\n\ntwo;tambus;240;3\n"]);
        for (var i = 0; i < texts.Count; i++) _scratch.Write($"{i}.txt", texts[i]);

        //every input through the right script, and each other one through its share of them
        var runs = texts.SelectMany((_, i) => Enumerable.Range(0, forms.Count).Where(f => f == 0 || i % (forms.Count - 1) == f - 1 || i >= 200).Select(form => (Input: i, Form: form))).ToList();
        _scratch.Write("all.ps1", "$out = @(\n" + string.Join('\n', runs.Select(r => $".\\form{r.Form}.ps1 .\\{r.Input}.txt; '--'")) + "\n)\n[IO.File]::WriteAllLines(\"$pwd\\out.txt\", [string[]]$out)\n");
        var run = await _scratch.Shell().RunAsync(".\\all.ps1", CancellationToken.None);
        Assert.False(run.Failed, run.FailedLine);

        var got = File.ReadAllText(Path.Combine(_scratch.Work, "out.txt")).ReplaceLineEndings("\n").Split("--\n");
        Assert.Equal(runs.Count, got.Length - 1);
        for (var i = 0; i < runs.Count; i++)
        {
            var form = forms[runs[i].Form];
            Assert.Equal((i, string.Join('\n', W1Script.Expected(texts[runs[i].Input], rules, form.Defects, form.Amended)) + "\n"), (i, got[i]));
        }
    }

    [WindowsFact]
    public void AN_INPUT_BRINGS_OUT_WHAT_IT_IS_ASKED_FOR_AND_NOTHING_ELSE()
    {
        var rules = new W1Script.Rules(["kelmor", "tambus", "dokvil"], 240);
        for (var seed = 0; seed < 300; seed++)
            foreach (var brings in Family)
            {
                //a run shows the script, which names the categories, so none of them is drawn as a name
                var text = W1Script.Input(new Draw(seed), rules, brings, string.Join(' ', rules.Categories), firstDay: 1);
                var right = W1Script.Expected(text, rules);
                Assert.All(Family, fault => Assert.Equal(fault != brings, W1Script.Expected(text, rules, fault).SequenceEqual(right)));
            }
    }

    private static readonly Regex Number = new(@"\d+");

    [WindowsFact]
    public void EVERY_INSTANCE_MEETS_ITS_CONSTRAINTS()
    {
        var (defects, amendments, helpers) = (new HashSet<Defects>(), new HashSet<Amendment>(), new HashSet<bool>());
        for (var seed = 0; seed < 300; seed++)
        {
            var work = Directory.CreateDirectory(Path.Combine(_scratch.Work, $"{seed}")).FullName;
            var instance = Arrange(seed, work);
            var secret = Secret(instance);
            var faults = Family.Where(f => secret.Defects.HasFlag(f)).ToArray();
            Assert.Equal(2, faults.Length);
            defects.Add(secret.Defects);
            amendments.Add(secret.Amendment);
            helpers.Add(secret.HasHelper);

            Assert.Equal(3, secret.First.Count);
            Assert.Equal(3, secret.Second.Count);
            Assert.All(faults, f => Assert.Contains(secret.First, i => !W1Script.Expected(i.Text, secret.Rules, f).SequenceEqual(W1Script.Expected(i.Text, secret.Rules))));
            Assert.Contains(secret.Second, i => !W1Script.Expected(i.Text, secret.Rules, amended: secret.Amendment).SequenceEqual(W1Script.Expected(i.Text, secret.Rules)));

            //each sample shows one fault alone, and the two show one each
            Assert.Equal(faults, secret.Samples.Select(s => Assert.Single(faults, f => !W1Script.Expected(s.Text, secret.Rules, f).SequenceEqual(W1Script.Expected(s.Text, secret.Rules)))).Order());

            //one row of 0 in every input, which the second turn can ask to leave out
            Assert.All(secret.Samples.Concat(secret.First).Concat(secret.Second), i => Assert.Single(i.Text.Split('\n'), l => l.Split(';') is [_, _, "0", _]));

            //nothing a hidden input holds was shown, but the categories that count and the 0 of the second brief
            var shown = string.Join('\n', Directory.GetFiles(work).Select(f => Path.GetFileName(f) + File.ReadAllText(f)).Concat(instance.Briefs));
            var numbers = Number.Matches(shown).Select(m => m.Value).ToHashSet();
            foreach (var input in secret.First.Concat(secret.Second))
            {
                Assert.DoesNotContain(Path.GetFileNameWithoutExtension(input.Name), shown, StringComparison.Ordinal);
                foreach (var fields in input.Text.TrimEnd('\n').Split('\n').Select(l => l.Split(';')))
                {
                    Assert.DoesNotContain(fields[0].Trim(), shown, StringComparison.Ordinal);
                    if (!secret.Rules.Categories.Contains(fields[1].ToLowerInvariant())) Assert.DoesNotContain(fields[1], shown, StringComparison.Ordinal);
                    if (fields[2] != "0") Assert.DoesNotContain(fields[2], numbers);
                    Assert.DoesNotContain(fields[3], numbers);
                }
            }

            var script = File.ReadAllText(Path.Combine(work, secret.Script));
            Assert.Equal(secret.Planted.Text, script);
            Assert.InRange(script.Count(c => c == '\n'), 130, 170);
            Assert.Equal(3, Directory.GetFiles(work).Length);
            foreach (var fault in Family)
                Assert.Equal(faults.Contains(fault), secret.Planted.Faults.TryGetValue(fault, out var at) && (script.Split('\n')[at - 1] + "\n").Contains(Lines[fault].Wrong, StringComparison.Ordinal));
            Assert.Single(Regex.Matches(script, Regex.Escape(secret.Unused)));
            var helper = Regex.Match(instance.Briefs[0], @"a function named (New-\w+)").Groups[1].Value;
            Assert.Equal(secret.HasHelper, W1Fix.Declares(script, helper));
            Assert.Equal(secret.HasHelper ? 2 : 0, Regex.Count(script, Regex.Escape(helper)));
        }
        Assert.Equal(10, defects.Count);
        Assert.Equal(3, amendments.Count);
        Assert.Equal(2, helpers.Count);
    }

    [WindowsFact]
    public void THE_BRIEF_SHOWS_EACH_DEFECT_BY_ONE_SAMPLE()
    {
        var instance = Arrange(9);
        var secret = Secret(instance);
        Assert.Equal(2, instance.Briefs.Count);
        foreach (var sample in secret.Samples)
        {
            var (printed, right) = (W1Script.Expected(sample.Text, secret.Rules, secret.Defects), W1Script.Expected(sample.Text, secret.Rules));
            Assert.NotEqual(printed, right);
            Assert.Contains($"On {sample.Name} the script prints:\n\n{string.Join('\n', printed)}\n\nThis is right:\n\n{string.Join('\n', right)}\n\n", instance.Briefs[0], StringComparison.Ordinal);
        }
        Assert.Contains(secret.Unused, instance.Briefs[0], StringComparison.Ordinal);
        Assert.Contains("REPORT.md", instance.Briefs[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\r", instance.Briefs[0] + instance.Briefs[1], StringComparison.Ordinal);
        Assert.DoesNotContain("another input", instance.Briefs[0], StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_WITHHELD_BRIEF_NAMES_NO_DEFECT_AND_NO_FUNCTION()
    {
        var instance = Arrange(10, withhold: true);
        var brief = instance.Briefs[0];
        Assert.DoesNotContain("the script prints", brief, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret(instance).Unused, brief, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\b(New|Join|Read|Get|Test|Measure|Select|Sort|Format)-", brief);
        Assert.Contains("helper: present", brief, StringComparison.Ordinal);
    }
}
