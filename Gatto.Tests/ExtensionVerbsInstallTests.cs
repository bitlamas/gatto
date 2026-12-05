using Gatto.Core.Repos;
using Gatto.Repl.Commands;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Tests;

//add, update and remove as both faces and the CLI reach them: the parse, the question, the lists of the no-name forms and the refusal before any of it
public class ExtensionVerbsInstallTests
{
    private static readonly RepoResult Ok = new(RepoOutcome.Done, [RepoLine.Of("ok")]);
    private readonly List<string> _ran = [];
    private readonly List<string> _said = [];
    private readonly List<string> _questions = [];

    private static RemovePlan Plan(string name) =>
        new(name, [new RemoveSource(name + ".csx", name)], [], false, false, [RepoLine.Of("extensions\\" + name + ".csx", Tone.Dim)], false);

    //a binding that records what ran, offering quill from someone/tools beside ink already installed, and a list with ink changed
    private ExtensionCommands Commands(bool refuses = false) => new(
        _ => { _ran.Add("list"); return Task.FromResult(refuses ? RepoResult.Refusal : new RepoResult(RepoOutcome.Done,
            [new RepoLine([new Part("someone/tools", PartKind.Repo)]) { Entries = [new("ink", "d", true, "changed"), new("quill", "d", false, "")] }])); },
        () => Ok, (_, _) => Task.FromResult(Ok), _ => Ok, () => null)
    {
        Add = (typed, say, _) => { _ran.Add("add " + typed); return Task.FromResult(refuses ? RepoResult.Refusal : Ok); },
        Update = (name, say, replace, _) => { _ran.Add("update " + name); return Task.FromResult(refuses ? RepoResult.Refusal : Ok); },
        PlanRemove = (typed, talked) => { _ran.Add("plan " + typed); return refuses ? (null, RepoResult.Refusal) : (Plan(typed), null); },
        Remove = plan => { _ran.Add("remove " + plan.Name); return new RepoResult(RepoOutcome.Done, [RepoLine.Of("removed " + plan.Name)]); },
        InstalledNames = () => { _ran.Add("installed"); return ["ink", "quill"]; },
        Refuses = () => refuses,
    };

    //a face that says rows into a list and answers each question from the queue, null standing for Esc
    private ExtensionFace Face(bool lists = true, params int?[] answers)
    {
        var q = new Queue<int?>(answers);
        return new(l => _said.Add(l.Text), (question, options) => { _questions.Add(question + " [" + string.Join(", ", options) + "]"); return q.Dequeue(); },
            lists, () => false);
    }

    private Task<(IReadOnlyList<SystemLine> Rows, RepoOutcome Outcome)> Run(string arg, ExtensionCommands c, ExtensionFace? face, string command = ExtensionVerbs.ReplCommand) =>
        ExtensionVerbs.RunRowsAsync(ExtensionVerbs.Words(arg), c, GlyphSet.Unicode, command, default, face);

    [Theory]
    [InlineData("add quill", "add quill")]
    [InlineData("add someone/tools/quill", "add someone/tools/quill")]
    [InlineData("update quill", "update quill")]
    public async Task ADD_AND_UPDATE_REACH_THEIR_FUNCTIONS(string arg, string ran)
    {
        var (rows, outcome) = await Run(arg, Commands(), Face());
        Assert.Equal([ran], _ran);
        Assert.Equal(RepoOutcome.Done, outcome);
        Assert.Equal(["ok"], rows.Select(r => r.Text));
    }

    [Fact]
    public async Task REMOVE_SAYS_WHAT_GOES_ASKS_WITH_KEEP_FIRST_AND_REMOVES_ON_REMOVE()
    {
        var (rows, _) = await Run("remove quill", Commands(), Face(true, 1));
        Assert.Equal(["plan quill", "remove quill"], _ran);
        Assert.Equal(["extensions\\quill.csx"], _said);
        Assert.Equal(["remove quill? [keep, remove]"], _questions);
        Assert.Equal(["removed quill"], rows.Select(r => r.Text));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task KEEP_AND_ESC_REMOVE_NOTHING(int? answer)
    {
        var (rows, outcome) = await Run("remove quill", Commands(), Face(true, answer));
        Assert.Equal(["plan quill"], _ran);
        Assert.Equal(RepoOutcome.Done, outcome);
        Assert.Equal(["nothing was removed"], rows.Select(r => r.Text));
    }

    [Fact]
    public async Task A_FACE_THAT_CANNOT_ASK_REFUSES_A_REMOVE_BEFORE_IT_DELETES()
    {
        var face = new ExtensionFace(l => _said.Add(l.Text), null, false, () => false);
        var (rows, outcome) = await Run("remove quill", Commands(), face, ExtensionVerbs.CliCommand);
        Assert.Equal(RepoOutcome.Usage, outcome);
        Assert.Equal(["gatto extensions remove asks first, which needs a terminal"], rows.Select(r => r.Text));
        Assert.DoesNotContain("remove quill", _ran);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("remove")]
    public async Task A_FORM_WITH_NO_NAME_ON_A_FACE_WITH_NO_LIST_ANSWERS_THE_USAGE(string arg)
    {
        var (_, outcome) = await Run(arg, Commands(), Face(lists: false));
        Assert.Equal(RepoOutcome.Usage, outcome);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task NO_NAME_ADD_LISTS_WHAT_IS_NOT_ON_DISK_AND_ADDS_THE_QUALIFIED_FORM()
    {
        await Run("add", Commands(), Face(true, 0));
        Assert.Equal(["list", "add someone/tools/quill"], _ran);
        Assert.Equal(["add an extension [someone/tools/quill]"], _questions);
    }

    [Fact]
    public async Task NO_NAME_UPDATE_LISTS_THE_CHANGED_ONES()
    {
        await Run("update", Commands(), Face(true, 0));
        Assert.Equal(["list", "update ink"], _ran);
        Assert.Equal(["update an extension [ink]"], _questions);
    }

    [Fact]
    public async Task NO_NAME_REMOVE_LISTS_THE_HOME_THEN_ASKS()
    {
        var (rows, _) = await Run("remove", Commands(), Face(true, 1, 1));
        Assert.Equal(["installed", "plan quill", "remove quill"], _ran);
        Assert.Equal(["remove an extension [ink, quill]", "remove quill? [keep, remove]"], _questions);
        Assert.Equal(["removed quill"], rows.Select(r => r.Text));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("remove")]
    [InlineData("add quill")]
    [InlineData("update quill")]
    [InlineData("remove quill")]
    public async Task UNDER_THE_REFUSAL_NO_LIST_OPENS_AND_NOTHING_IS_FETCHED_OR_DELETED(string arg)
    {
        var (rows, outcome) = await Run(arg, Commands(refuses: true), Face(true, 0, 0));
        Assert.Equal(RepoOutcome.Refused, outcome);
        Assert.Equal(["/extensions " + arg.Split(' ')[0] + " runs only at a terminal"], rows.Select(r => r.Text));
        Assert.Empty(_questions);
        Assert.DoesNotContain(_ran, r => r is "list" or "installed" || r.StartsWith("remove ", StringComparison.Ordinal));
    }

    [Fact]
    public void THE_FETCH_ROWS_DRAW_THE_ARROW_THE_SHORT_HOME_AND_A_HASH_CUT_TO_ITS_TWO_ENDS()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var index = "12345" + new string('a', 54) + "67890";
        var file = "fedcb" + new string('b', 54) + "a9876";
        var rows = ExtensionVerbs.Lines(
        [
            new RepoLine([new Part(Path.Combine(profile, ".gatto", "extensions", "quill.csx"), PartKind.Destination)], Tone.Dim),
            new RepoLine([new Part("quill.csx: sha256 "), new Part(index, PartKind.Sha), new Part(", file "), new Part(file, PartKind.Sha)], Tone.Warn),
        ], GlyphSet.Unicode, ExtensionVerbs.ReplCommand);
        Assert.Equal(GlyphSet.Unicode.Right + " " + Path.Combine("~", ".gatto", "extensions", "quill.csx"), rows[0]);
        Assert.Equal("quill.csx: sha256 12345" + GlyphSet.Unicode.Ellipsis + "67890, file fedcb" + GlyphSet.Unicode.Ellipsis + "a9876", rows[1]);
    }

    [Fact]
    public async Task THE_NAME_A_ROW_IS_ABOUT_IS_BRIGHT_AND_A_QUALIFIED_NAME_IS_INKED_AS_A_COMMAND()
    {
        var c = Commands() with { };
        var withRows = new ExtensionCommands(c.List, c.RepoList, c.RepoAdd, c.RepoRemove, c.RecordNote)
        {
            Add = (_, _, _) => Task.FromResult(new RepoResult(RepoOutcome.Failed,
            [
                new RepoLine([new Part("no repository offers "), new Part("quill", PartKind.Subject), new Part(" on its own")], Tone.Dim),
                new RepoLine([new Part("someone/tools/quill", PartKind.Qualified)], Tone.Dim),
            ])),
        };
        var (rows, _) = await Run("add quill", withRows, Face());
        Assert.Contains(rows[0].Spans!, s => s is { Text: "quill", Ink: SystemInk.Bright });
        Assert.Contains(rows[1].Spans!, s => s is { Text: "someone/tools/quill", Ink: SystemInk.Command });
    }
}
