using Gatto.Core.Repos;
using Gatto.Repl.Commands;
using Gatto.Terminal;

namespace Gatto.Tests;

//the words after /extensions and gatto extensions, each form reaching its one function, and the rows drawn the same on both faces
public class ExtensionVerbsTests
{
    private static readonly RepoResult Ok = new(RepoOutcome.Done, [RepoLine.Of("ok")]);

    private static readonly string[] Usage = ["usage: /extensions [list | add <name> | update <name> | remove <name>]",
        "       /extensions repo [list | add <address> | remove <address>]"];

    //a binding that records which function ran and with what
    private static (ExtensionCommands Commands, List<string> Ran) Recording()
    {
        var ran = new List<string>();
        return (new ExtensionCommands(
            _ => { ran.Add("list"); return Task.FromResult(Ok); },
            () => { ran.Add("repo list"); return Ok; },
            (typed, _) => { ran.Add("repo add " + typed); return Task.FromResult(Ok); },
            typed => { ran.Add("repo remove " + typed); return Ok; }, () => null), ran);
    }

    [Theory]
    [InlineData("list", "list")]
    [InlineData("repo list", "repo list")]
    [InlineData("repo add someone/tools", "repo add someone/tools")]
    [InlineData("  repo   remove   https://github.com/someone/tools  ", "repo remove https://github.com/someone/tools")]
    public async Task EACH_WORDED_FORM_REACHES_ITS_FUNCTION(string arg, string ran)
    {
        var (c, log) = Recording();
        var (lines, outcome) = await ExtensionVerbs.RunAsync(ExtensionVerbs.Words(arg), c, GlyphSet.Unicode, ExtensionVerbs.ReplCommand, default);
        Assert.Equal([ran], log);
        Assert.Equal(RepoOutcome.Done, outcome);
        Assert.Equal(["ok"], lines);
    }

    [Theory]
    [InlineData("wobble")]
    [InlineData("LIST")]
    [InlineData("list extra")]
    [InlineData("repo")]
    [InlineData("repo add")]
    [InlineData("repo remove")]
    [InlineData("repo list extra")]
    [InlineData("repo add a/b c/d")]
    [InlineData("add a b")]
    [InlineData("update a b")]
    [InlineData("remove a b")]
    [InlineData("ADD quill")]
    public async Task ANY_OTHER_FORM_ANSWERS_THE_USAGE_AND_RUNS_NOTHING(string arg)
    {
        var (c, log) = Recording();
        var (lines, outcome) = await ExtensionVerbs.RunAsync(ExtensionVerbs.Words(arg), c, GlyphSet.Unicode, ExtensionVerbs.ReplCommand, default);
        Assert.Empty(log);
        Assert.Equal(RepoOutcome.Usage, outcome);
        Assert.Equal(Usage, lines);
    }

    [Fact]
    public void THE_USAGE_ROWS_FIT_80_COLUMNS_ON_BOTH_FACES()
    {
        Assert.All(ExtensionVerbs.Usage(ExtensionVerbs.ReplCommand), l => Assert.True(l.Length <= 80));
        Assert.All(ExtensionVerbs.Usage(ExtensionVerbs.CliCommand), l => Assert.True(l.Length <= 80));
    }

    [Fact]
    public async Task A_REFUSAL_NAMES_THE_VERB_AS_TYPED_AND_THE_FACE()
    {
        var c = new ExtensionCommands(_ => Task.FromResult(RepoResult.Refusal), () => Ok,
            (_, _) => Task.FromResult(RepoResult.Refusal), _ => RepoResult.Refusal, () => null);
        Assert.Equal(["/extensions repo add runs only at a terminal"],
            (await ExtensionVerbs.RunAsync(["repo", "add", "a/b"], c, GlyphSet.Unicode, ExtensionVerbs.ReplCommand, default)).Lines);
        Assert.Equal(["gatto extensions list runs only at a terminal"],
            (await ExtensionVerbs.RunAsync(["list"], c, GlyphSet.Unicode, ExtensionVerbs.CliCommand, default)).Lines);
    }

    [Fact]
    public void EVERY_TEXT_A_REPOSITORY_WROTE_IS_CUT_BY_ITS_KIND()
    {
        var bidi = char.ConvertFromUtf32(0x202E);
        var rows = ExtensionVerbs.Lines(
        [
            new RepoLine([new Part("quill", PartKind.Name), new Part("  "), new Part(bidi + "  ", PartKind.Licence)], Indent: 1),
            new RepoLine([new Part(new string('d', 200) + bidi, PartKind.Description)], Indent: 2),
            new RepoLine([new Part("x" + bidi + "y", PartKind.Host)]),
            new RepoLine([new Part(ExtensionRepos.AddForm, PartKind.Command)]),
        ], GlyphSet.Ascii, ExtensionVerbs.CliCommand);

        Assert.Equal("  quill  no licence stated", rows[0]);
        Assert.Equal("    " + new string('d', RepoText.DescriptionCells - 3) + "...", rows[1]);
        Assert.Equal("xy", rows[2]);
        Assert.Equal("gatto extensions repo add <owner>/<repo>", rows[3]);
    }
}
