using Gatto.Core.Client;
using Gatto.Core.Skills;
using Gatto.Repl.Commands;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//the /skills panel through the rich face: each skill and each folder that is not one, the detail's label, the empty panel and the panel mid-turn
[Collection("e2e")]
public sealed class SkillsPanelReplTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-skills-panel-").FullName;
    private readonly string _cwd;

    public SkillsPanelReplTests()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        _cwd = Directory.CreateDirectory(Path.Combine(_home, "project")).FullName;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_home, recursive: true); }
        catch (Exception) { }   //a test that failed mid-run may still hold the folder for a moment
    }

    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);
    private static readonly ConsoleKeyInfo EnterKey = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Down = new('\0', ConsoleKey.DownArrow, false, false, false);

    private static readonly DateTime Start = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Skill S(string name, SkillPlace place, int minutes, IReadOnlyList<string>? keys = null) =>
        new(name, "does " + name, "a body of some length", $@"C:\h\skills\{name}\SKILL.md", $@"C:\h\skills\{name}", place, Start.AddMinutes(minutes), keys ?? [], false);

    private static readonly SkillSet Found = new(
        [S("deploy", SkillPlace.Home, 0, ["allowed-tools", "model"]), S("lint", SkillPlace.Project, 1)],
        [new NotSkill(@"C:\p\.claude\skills\deploy", SkillPlace.ClaudeProject, @"same name as C:\h\skills\deploy\SKILL.md"),
         new NotSkill(@"C:\h\skills\broken", SkillPlace.Home, "not read: the frontmatter does not parse"),
         new NotSkill(@"C:\h\skills\empty", SkillPlace.Home, "not read: SKILL.md is empty")]);

    private static readonly IReadOnlyList<SkillRow> OnlyDeploy = [new("deploy", "does deploy", @"C:\h\skills\deploy\SKILL.md")];

    private RichReplHarness Harness(SkillSet set, IReadOnlyList<SkillRow>? listed = null, bool listOn = true) =>
        new(_cwd, listSkills: () => set, listedSkills: () => listed ?? OnlyDeploy, skillsList: listOn);

    private static async Task Release(RichReplHarness h)
    {
        await h.UntilAsync(() => h.Keys.Pending == 0, Waits.Bound);
        await Task.Delay(100);
        _ = h.Keys.KeyAvailable;
    }

    private static async Task Press(RichReplHarness h, ConsoleKeyInfo key)
    {
        _ = h.Keys.KeyAvailable;
        h.Keys.Key(key);
        await h.UntilAsync(() => h.Keys.Pending == 0, Waits.Bound);
    }

    private static async Task Shows(RichReplHarness h, Func<string, bool> holds, string what) =>
        Assert.True(await h.UntilAsync(() => holds(h.ScreenText()), Waits.Bound), $"{what}:\n{h.ScreenText()}");

    [Fact]
    public async Task SKILLS_LISTS_EACH_SKILL_AND_EACH_FOLDER_THAT_IS_NOT_ONE_WITH_ITS_REASON()
    {
        var h = Harness(Found);
        var run = h.RunAsync(60_000);
        Assert.DoesNotContain("deploy", h.ScreenText(), StringComparison.Ordinal);

        h.Keys.Line("/skills");
        await Shows(h, s => s.Contains("does deploy") && s.Contains("does lint") && s.Contains("project"), "the panel never listed the two skills with their places");
        await Shows(h, s => s.Contains(@"same name as C:\h\skills\deploy\SKILL.md") && s.Contains("claude project"), "the losing folder never showed the path that won");
        await Shows(h, s => s.Contains("not read: the frontmatter does not parse") && s.Contains("not read: SKILL.md is empty"), "an unread folder never showed its reason");

        await Press(h, EnterKey);
        await Shows(h, s => s.Contains(@"C:\h\skills\deploy\SKILL.md") && s.Contains("tokens") && s.Contains("read and not acted on: allowed-tools, model") && s.Contains("listed"),
            "the detail never showed the path, the size, the keys and the label");
        await Press(h, Esc);
        await Shows(h, s => s.Contains("skills · 2 found") && s.Contains("does lint"), "Esc in the detail never returned to the list, counting the skills alone");
        await Press(h, Down);
        await Press(h, EnterKey);
        await Shows(h, s => s.Contains("not listed, over the budget"), "a skill the list left out never said so");
        await Press(h, Esc);
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task AN_EMPTY_HOME_OPENS_THE_PANEL_WITH_ONE_ROW()
    {
        var h = Harness(SkillSet.Empty, listed: []);
        var run = h.RunAsync(60_000);

        h.Keys.Line("/skills");
        await Shows(h, s => s.Contains("skills · 0 found") && s.Contains("no skills found") && s.Contains("Esc close"), "the empty panel never said there were none");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task SKILLS_WHILE_A_TURN_RUNS_OPENS_THE_PANEL()
    {
        var h = Harness(Found);
        var held = new TaskCompletionSource();
        h.Client.HoldNextTurn = ct => held.Task.WaitAsync(ct);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("the answer"), new StreamEvent.Finished("stop", null));
        var run = h.RunAsync(60_000);

        h.Keys.Line("go");
        Assert.True(await h.UntilAsync(() => h.Client.Requests.Count == 1, Waits.Bound), "the turn never started");
        h.Keys.Line("/skills");
        await Shows(h, s => s.Contains("does deploy") && s.Contains("Enter detail   Esc close"), "the mid-turn panel never opened");
        held.SetResult();
        Assert.True(await h.UntilAsync(() => h.Saw("the answer"), Waits.Bound), "the turn's text never landed behind the panel");
        await Press(h, Esc);
        await Release(h);
        h.Keys.Line("/quit");
        await run;
    }

    //each label from the state that produces it, read from what was composed
    [Fact]
    public void THE_FOUR_LABELS_COME_FROM_WHAT_WAS_COMPOSED()
    {
        var deploy = Found.Skills[0];
        var lint = Found.Skills[1];

        Assert.Equal("listed", SkillsPanel.Label(deploy, OnlyDeploy, listOn: true));
        Assert.Equal("not listed, over the budget", SkillsPanel.Label(lint, OnlyDeploy, listOn: true));
        Assert.Equal("not listed, the list is off", SkillsPanel.Label(deploy, [], listOn: false));
        Assert.Equal("not listed, this seat gets no list", SkillsPanel.Label(deploy, [], listOn: true));
    }

    [Fact]
    public void THE_PLAIN_FACE_PRINTS_THE_SAME_ROWS_AS_LINES()
    {
        var lines = SkillsPanel.Lines(Found, OnlyDeploy, listOn: true);

        Assert.Equal("  deploy  does deploy  (home, listed)", lines[0]);
        Assert.Equal("  lint  does lint  (project, not listed, over the budget)", lines[1]);
        Assert.Equal(@"  deploy  same name as C:\h\skills\deploy\SKILL.md  (claude project)", lines[2]);
        Assert.Equal(["no skills found"], SkillsPanel.Lines(SkillSet.Empty, [], listOn: true));
    }
}
