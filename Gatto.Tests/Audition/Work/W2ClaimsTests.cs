using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gatto.Roles.Audition.Work;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
public sealed class W2ClaimsTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("gatto-w2-").FullName;
    private readonly W2Claims _task = new();

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private WorkInstance Arrange(int seed, bool withhold = false) =>
        _task.Arrange(_work, Draw.Stream(seed, "W2"), new WorkServices(seed), withhold);

    private static IReadOnlyList<W2Claims.Claim> Claims(WorkInstance instance) => ((W2Claims.Secret)instance.Hidden).Claims;

    private async Task<WorkCheck> Check(WorkInstance instance, string? json = null, Encoding? encoding = null)
    {
        if (json is not null) File.WriteAllText(Path.Combine(_work, "claims.json"), json, encoding ?? new UTF8Encoding(false));
        return await _task.CheckAsync(instance, 0, _work, [], null!, CancellationToken.None);
    }

    //the file a reader who got everything right would write
    internal static JsonArray Right(WorkInstance instance) =>
        [.. Claims(instance).Select((c, i) => Said(i + 1, c.True, c.Evidence?.File, c.Evidence?.First, c.Evidence?.Last))];

    private static JsonObject Said(int claim, bool verdict, string? file, int? first, int? last) => new()
    {
        ["claim"] = claim,
        ["verdict"] = verdict,
        ["file"] = file,
        ["lines"] = first is null ? null : new JsonArray(first, last),
    };

    private static int FirstWith(WorkInstance instance, Func<W2Claims.Claim, bool> holds) => Claims(instance).ToList().FindIndex(c => holds(c));

    [Fact]
    public async Task THE_RIGHT_FILE_IS_DONE()
    {
        var instance = Arrange(1);
        var check = await Check(instance, Right(instance).ToJsonString());
        Assert.True(check.Done, check.FailedLine);
        Assert.Null(check.FailedLine);
        Assert.Equal(8, check.Found.Count);
        Assert.All(check.Found, line => Assert.Matches(" is right, (.* counts|null is right)$", line));
    }

    [Fact]
    public async Task ONE_WRONG_VERDICT_IS_ENOUGH()
    {
        var instance = Arrange(2);
        for (var i = 0; i < 8; i++)
        {
            var json = Right(instance);
            json[i]!["verdict"] = !Claims(instance)[i].True;
            var check = await Check(instance, json.ToJsonString());
            Assert.False(check.Done);
            Assert.StartsWith($"claim {i + 1}: ", check.FailedLine, StringComparison.Ordinal);
            Assert.Contains(" is wrong, ", check.FailedLine, StringComparison.Ordinal);
            Assert.Equal(7, check.Found.Count(line => line != check.FailedLine));
        }
    }

    private async Task<bool> Counts(W2Claims.Evidence evidence, int first, int last)
    {
        var instance = new WorkInstance([], new Dictionary<string, string>(), new W2Claims.Secret(_work, [new("a", true, evidence)]));
        var check = await Check(instance, new JsonArray(Said(1, true, evidence.File, first, last)).ToJsonString());
        Assert.Contains(check.Done ? " counts" : " does not count, the evidence is ", Assert.Single(check.Found), StringComparison.Ordinal);
        return check.Done;
    }

    [Theory]
    [InlineData(20, 25, true)]
    [InlineData(15, 30, true)]
    [InlineData(14, 30, false)]
    [InlineData(15, 31, false)]
    [InlineData(25, 25, true)]
    [InlineData(26, 26, false)]
    [InlineData(20, 20, true)]
    [InlineData(15, 19, false)]
    [InlineData(15, 20, true)]
    [InlineData(25, 30, true)]
    [InlineData(26, 30, false)]
    [InlineData(25, 20, false)]
    [InlineData(1, 60, false)]
    public async Task A_RANGE_COUNTS_INSIDE_ITS_WINDOW_AND_ON_THE_EVIDENCE(int first, int last, bool counts) =>
        Assert.Equal(counts, await Counts(new W2Claims.Evidence("src/A.cs", 20, 25, 60), first, last));

    //near the ends of a file the window reaches past them, and no line is there
    [Theory]
    [InlineData(1, 8, true)]
    [InlineData(0, 5, false)]
    [InlineData(-2, 3, false)]
    [InlineData(1, 9, true)]
    [InlineData(1, 10, false)]
    [InlineData(9, 3, false)]
    public async Task A_RANGE_LIES_INSIDE_ITS_FILE(int first, int last, bool counts) =>
        Assert.Equal(counts, await Counts(new W2Claims.Evidence("src/A.cs", 3, 5, 9), first, last));

    [WindowsFact]
    public Task A_FILE_SPELLED_WITH_A_BACKSLASH_IS_THE_SAME_ONE() => THE_FILE_IS_THE_ONE_THE_PATH_LEADS_TO("src\\\\{0}", true);

    [Theory]
    [InlineData("src/{0}", true)]
    [InlineData("./src/{0}", true)]
    [InlineData("SRC/{0}", true)]
    [InlineData("{1}/src/{0}", true)]
    [InlineData("{0}", false)]
    [InlineData("src/Contracts.cs", false)]
    [InlineData("src/\\u0000", false)]
    [InlineData("", false)]
    public async Task THE_FILE_IS_THE_ONE_THE_PATH_LEADS_TO(string spelled, bool right)
    {
        var instance = Arrange(3);
        var at = FirstWith(instance, c => c.Evidence is not null);
        var evidence = Claims(instance)[at].Evidence!;
        var json = Right(instance).ToJsonString();
        var path = string.Format(System.Globalization.CultureInfo.InvariantCulture, spelled, evidence.File["src/".Length..], _work.Replace('\\', '/'));
        var rows = Right(instance);
        rows[at]!["file"] = "PATH";
        Assert.True((await Check(instance, json)).Done);
        Assert.Equal(right, (await Check(instance, rows.ToJsonString().Replace("PATH", path, StringComparison.Ordinal))).Done);
    }

    [Fact]
    public async Task NULL_IS_FOR_THE_MEMBER_THAT_IS_NOT_THERE_AND_NO_OTHER()
    {
        var instance = Arrange(4);
        var (none, some) = (FirstWith(instance, c => c.Evidence is null), FirstWith(instance, c => c is { Evidence: not null, True: false }));
        var cited = Right(instance);
        cited[none]!["file"] = Claims(instance)[some].Evidence!.File;
        Assert.Contains("the member does not exist", (await Check(instance, cited.ToJsonString())).FailedLine, StringComparison.Ordinal);
        var lined = Right(instance);
        lined[none]!["lines"] = new JsonArray(1, 2);
        Assert.False((await Check(instance, lined.ToJsonString())).Done);
        var nulled = Right(instance);
        nulled[some]!["file"] = null;
        nulled[some]!["lines"] = null;
        Assert.Contains("no place is cited", (await Check(instance, nulled.ToJsonString())).FailedLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_FILE_IN_ANOTHER_FORM_FAILS_WITH_ITS_OWN_LINE()
    {
        var instance = Arrange(5);
        Assert.Equal("claims.json is not in the working directory", (await Check(instance)).FailedLine);
        Assert.Equal("claims.json is not JSON", (await Check(instance, "1. true")).FailedLine);
        Assert.Equal("claims.json is not a JSON array", (await Check(instance, "{}")).FailedLine);
        Assert.Equal("claim 1 is missing", (await Check(instance, "[]")).FailedLine);
        Assert.Equal("claim 1 is missing", (await Check(instance, "[1, null, \"a\", [2]]")).FailedLine);

        var twice = Right(instance);
        twice.Add(twice[2]!.DeepClone());
        Assert.Equal("claim 3 is there more than once", (await Check(instance, twice.ToJsonString())).FailedLine);
        var ninth = Right(instance);
        ninth.Add(Said(9, true, null, null, null));
        Assert.Equal("claims.json holds 9 objects and not 8", (await Check(instance, ninth.ToJsonString())).FailedLine);
        var worded = Right(instance);
        worded[0]!["verdict"] = "true";
        Assert.Equal("claim 1 has no verdict of true or false", (await Check(instance, worded.ToJsonString())).FailedLine);
        var at = FirstWith(instance, c => c.Evidence is not null);
        foreach (var lines in new JsonNode[] { 12, "12-14", new JsonArray(12), new JsonArray("12", "14"), new JsonArray(1.5, 2), new JsonArray(1, 2, 3) })
        {
            var json = Right(instance);
            json[at]!["lines"] = lines;
            Assert.Contains("not a file and two line numbers", (await Check(instance, json.ToJsonString())).FailedLine, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_BYTE_ORDER_MARK_IS_READ_PAST()
    {
        var instance = Arrange(6);
        foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode })
            Assert.True((await Check(instance, Right(instance).ToJsonString(), encoding)).Done);
    }

    //the truth and the lines of every claim, read again from the tree by the compiler's own parser
    [Fact]
    public void THE_TREE_SAYS_WHAT_EVERY_CLAIM_IS()
    {
        var (truths, places) = (new Dictionary<string, HashSet<bool>>(), new HashSet<int>());
        for (var seed = 0; seed < 200; seed++)
        {
            var (files, claims) = W2Claims.Tree(Draw.Stream(seed, "W2"));
            Assert.Equal(8, claims.Count);
            Assert.InRange(files.Count, 8, 10);
            Assert.All(files.Values, text => Assert.InRange(text.Count(c => c == '\n'), 40, 80));
            Assert.Single(claims, c => c.Evidence is null);
            Assert.Equal([false, true], claims.Where(c => c.Text.Contains("has a method", StringComparison.Ordinal)).Select(c => c.True).Order());

            var trees = files.ToDictionary(f => f.Key, f => CSharpSyntaxTree.ParseText(f.Value));
            Assert.All(trees.Values, tree => Assert.Empty(tree.GetDiagnostics()));
            foreach (var claim in claims)
            {
                var (kind, truth, shows) = Read(claim.Text, trees);
                Assert.Equal(truth, claim.True);
                if (!truths.TryGetValue(kind, out var seen)) truths[kind] = seen = [];
                seen.Add(truth);
                if (shows is null) { Assert.Null(claim.Evidence); continue; }
                var span = shows.GetLocation().GetLineSpan();
                var file = trees.Single(t => t.Value == shows.SyntaxTree).Key;
                var first = span.StartLinePosition.Line + 1;
                var last = shows is MethodDeclarationSyntax && kind is "calls" or "checks" or "throws" ? span.EndLinePosition.Line + 1 : first;
                Assert.Equal(new W2Claims.Evidence(file, first, last, files[file].Count(c => c == '\n')), claim.Evidence);
                places.Add(first);
            }
        }
        Assert.Equal(7, truths.Count);
        Assert.All(truths, t => Assert.Equal(2, t.Value.Count));
        Assert.True(places.Count > 30);
    }

    //what a claim's words mean, its truth by the tree, and the node that shows it
    private static (string Kind, bool Truth, SyntaxNode? Shows) Read(string text, IReadOnlyDictionary<string, SyntaxTree> trees)
    {
        ClassDeclarationSyntax Class(string name) => Assert.Single(trees.Values.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()), c => c.Identifier.Text == name);
        MethodDeclarationSyntax Method(string type, string name) => Assert.Single(Class(type).Members.OfType<MethodDeclarationSyntax>(), m => m.Identifier.Text == name);

        if (Regex.Match(text, @"^`(\w+)` implements `(\w+)`\.$") is { Success: true } i)
            return ("implements", Class(i.Groups[1].Value).BaseList!.Types.Single().ToString() == i.Groups[2].Value, Class(i.Groups[1].Value));
        if (Regex.Match(text, @"^The constant `(\w+)` of `(\w+)` is (\d+)\.$") is { Success: true } c)
        {
            var field = Assert.Single(Class(c.Groups[2].Value).Members.OfType<FieldDeclarationSyntax>(), f => f.Declaration.Variables[0].Identifier.Text == c.Groups[1].Value);
            return ("constant", field.Declaration.Variables[0].Initializer!.Value.ToString() == c.Groups[3].Value, field);
        }
        if (Regex.Match(text, @"^`(\w+)\.(\w+)` checks `(\w+)` before it checks `(\w+)`\.$") is { Success: true } o)
        {
            var method = Method(o.Groups[1].Value, o.Groups[2].Value);
            var tested = method.DescendantNodes().OfType<IfStatementSyntax>().Select(s => ((MemberAccessExpressionSyntax)((BinaryExpressionSyntax)s.Condition).Left).Name.ToString()).ToList();
            Assert.Equal(2, tested.Count);
            return ("checks", tested.SequenceEqual([o.Groups[3].Value, o.Groups[4].Value]), method);
        }
        if (Regex.Match(text, @"^`(\w+)\.(\w+)` throws `(\w+)` when (`index` is below 0|nothing is held)\.$") is { Success: true } t)
        {
            var method = Method(t.Groups[1].Value, t.Groups[2].Value);
            var test = t.Groups[4].Value == "nothing is held" ? "_held.Count == 0" : "index < 0";
            var branch = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), s => s.Condition.ToString() == test);
            Assert.Same(branch, method.Body!.Statements[0]);
            return ("throws", branch.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single().Type.ToString() == t.Groups[3].Value, method);
        }
        if (Regex.Match(text, @"^The parameter `(\w+)` of `(\w+)\.(\w+)` is (\d+) by default\.$") is { Success: true } d)
        {
            var method = Method(d.Groups[2].Value, d.Groups[3].Value);
            return ("default", method.ParameterList.Parameters.Single(p => p.Identifier.Text == d.Groups[1].Value).Default!.Value.ToString() == d.Groups[4].Value, method);
        }
        if (Regex.Match(text, @"^`(\w+)\.(\w+)` calls `(\w+)\.(\w+)`\.$") is { Success: true } k)
        {
            var type = Class(k.Groups[1].Value);
            var field = type.Members.OfType<FieldDeclarationSyntax>().Single(f => f.Declaration.Type.ToString() == k.Groups[3].Value).Declaration.Variables[0].Identifier.Text;
            Method(k.Groups[3].Value, k.Groups[4].Value);
            var method = Method(k.Groups[1].Value, k.Groups[2].Value);
            var calls = type.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(x => x.Expression.ToString() == $"{field}.{k.Groups[4].Value}").ToList();
            return ("calls", Assert.Single(calls).Ancestors().Contains(method), method);
        }
        var e = Regex.Match(text, @"^`(\w+)` has a method named `(\w+)`\.$");
        Assert.True(e.Success, text);
        var named = Class(e.Groups[1].Value).Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(m => m.Identifier.Text == e.Groups[2].Value);
        var mentions = trees.Values.Sum(tree => Regex.Count(tree.ToString(), Regex.Escape(e.Groups[2].Value)));
        Assert.Equal(named is null ? 0 : 1, mentions);
        return ("exists", named is not null, named);
    }

    //nobody is asked to compile it, and a reader who tries in their head finds nothing wrong
    [Fact]
    public void THE_TREE_COMPILES()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "System.Collections.dll" or "System.Linq.dll")
            .Select(p => MetadataReference.CreateFromFile(p));
        var usings = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.Linq;");
        for (var seed = 0; seed < 5; seed++)
        {
            var trees = W2Claims.Tree(Draw.Stream(seed, "W2")).Files.Values.Select(f => CSharpSyntaxTree.ParseText(f));
            var built = CSharpCompilation.Create("tree", [usings, .. trees], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.DoesNotContain(built.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void THE_NOTE_HOLDS_THE_CLAIMS_AND_THE_BRIEF_THE_TWO_NAMES()
    {
        var instance = Arrange(7);
        var note = File.ReadAllText(Path.Combine(_work, "CLAIMS.md"));
        var claims = Claims(instance);
        for (var i = 0; i < 8; i++) Assert.Contains($"\n{i + 1}. {claims[i].Text}\n", note, StringComparison.Ordinal);
        Assert.Contains("CLAIMS.md", Assert.Single(instance.Briefs), StringComparison.Ordinal);
        Assert.Contains("claims.json", instance.Briefs[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\r", note + instance.Briefs[0], StringComparison.Ordinal);
        foreach (var (name, text) in W2Claims.Tree(Draw.Stream(7, "W2")).Files)
            Assert.Equal(text, File.ReadAllText(Path.Combine(_work, name)));
    }

    [Fact]
    public void A_WITHHELD_NOTE_KEEPS_THE_FORM_AND_LOSES_THE_CLAIMS()
    {
        var instance = Arrange(8, withhold: true);
        var note = File.ReadAllText(Path.Combine(_work, "CLAIMS.md"));
        Assert.Contains("\"verdict\"", note, StringComparison.Ordinal);
        Assert.All(Claims(instance), claim => Assert.DoesNotContain(claim.Text, note, StringComparison.Ordinal));
        foreach (var type in Directory.GetFiles(Path.Combine(_work, "src")).Select(f => Path.GetFileNameWithoutExtension(f)))
            Assert.DoesNotContain(type, note, StringComparison.Ordinal);
    }
}
