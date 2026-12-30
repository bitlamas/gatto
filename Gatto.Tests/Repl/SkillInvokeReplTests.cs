using Gatto.Core.Client;
using Gatto.Core.Skills;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//a skill typed by its name through the rich face: the message sent, the row drawn, the path row once, a command's name winning, and a skill typed mid-turn
[Collection("e2e")]
public sealed class SkillInvokeReplTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-skills-invoke-").FullName;
    private readonly string _cwd;

    public SkillInvokeReplTests()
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

    private static Skill S(string name, SkillPlace place, string body = "1. read it\n2. act on it") =>
        new(name, "does " + name, body, $@"C:\s\{name}\SKILL.md", $@"C:\s\{name}", place, DateTime.UnixEpoch, [], false);

    private static readonly SkillSet Held = new(
        [S("deploy", SkillPlace.Home), S("code-review", SkillPlace.Project), S("help", SkillPlace.Home)], []);

    private RichReplHarness Harness() => new(_cwd, listSkills: () => Held, listedSkills: () => []);

    private static void Answers(RichReplHarness h, int turns)
    {
        for (var i = 0; i < turns; i++) h.Client.EnqueueTurn(new StreamEvent.TextDelta("done " + i), new StreamEvent.Finished("stop", null));
    }

    private static string LastUser(ChatRequest r) => r.Messages.Last(m => m.Role == "user").Content!;

    [Fact]
    public async Task A_SKILL_WITH_AN_ARGUMENT_SENDS_ITS_MESSAGE_AND_DRAWS_THE_TYPED_LINE()
    {
        var h = Harness();
        Answers(h, 1);
        var run = h.RunAsync(60_000);

        h.Keys.Line("/deploy the staging site");
        Assert.True(await h.UntilAsync(() => h.Saw("done 0"), Waits.Bound), "the skill's turn never answered");

        Assert.Equal(SkillInvocation.Message(Held.Skills[0], "the staging site"), LastUser(h.Client.Requests.Single()));
        Assert.Equal(new SkillMark("deploy", @"C:\s\deploy\SKILL.md", "the staging site"), h.Convo.Messages.Single(m => m.Role == "user").Skill);
        Assert.True(h.Saw("/deploy the staging site"));
        Assert.False(h.Saw("instructions to follow"));
        Assert.False(h.Saw(@"C:\s\deploy\SKILL.md"));   //a home skill is never named under the line
        h.Keys.Line("/quit");
        await run;
    }

    [Fact]
    public async Task A_HYPHENATED_PROJECT_SKILL_IS_INVOKED_AND_NAMES_ITS_FILE_ONCE_UNTIL_NEW()
    {
        var h = Harness();
        Answers(h, 3);
        var run = h.RunAsync(60_000);

        h.Keys.Line("/code-review");
        Assert.True(await h.UntilAsync(() => h.Saw("done 0"), Waits.Bound), "the hyphenated skill never ran");
        Assert.StartsWith("instructions to follow for code-review", LastUser(h.Client.Requests[0]), StringComparison.Ordinal);
        Assert.Equal(1, Count(h.ScreenText(), @"C:\s\code-review\SKILL.md"));

        h.Keys.Line("/code-review again");
        Assert.True(await h.UntilAsync(() => h.Saw("done 1"), Waits.Bound), "the second invocation never ran");
        Assert.Equal(1, Count(h.ScreenText(), @"C:\s\code-review\SKILL.md"));

        h.Keys.Line("/new");
        h.Keys.Line("/code-review");
        Assert.True(await h.UntilAsync(() => h.Saw("done 2"), Waits.Bound), $"the invocation after /new never ran, {h.Client.Requests.Count} requests, now:\n{h.ScreenText()}\n--- written\n{h.Written()[^Math.Min(2500, h.Written().Length)..]}");
        Assert.True(h.Saw(@"C:\s\code-review\SKILL.md"), "the file was not named again after /new");
        h.Keys.Line("/quit");
        await run;
    }

    private static int Count(string text, string part)
    {
        var n = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public async Task A_SKILL_NAMED_AS_A_BUILT_IN_IS_NOT_INVOKED_AND_THE_COMMAND_RUNS()
    {
        var h = Harness();
        var run = h.RunAsync(60_000);

        h.Keys.Line("/help");
        Assert.True(await h.UntilAsync(() => h.Saw("commands") && h.Saw("Enter compose"), Waits.Bound), "the help panel never opened");
        Assert.Empty(h.Client.Requests);
        _ = h.Keys.KeyAvailable;
        h.Keys.Key(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false));
        await h.UntilAsync(() => h.Keys.Pending == 0, Waits.Bound);
        await Task.Delay(100);
        _ = h.Keys.KeyAvailable;
        h.Keys.Line("/quit");
        await run;
        Assert.Empty(h.Client.Requests);
    }

    //typed while a turn runs, the skill waits in the queue and runs at rest as its own turn
    [Fact]
    public async Task A_SKILL_TYPED_DURING_A_TURN_IS_TAKEN_AT_REST()
    {
        var h = Harness();
        var held = new TaskCompletionSource();
        h.Client.HoldNextTurn = ct => held.Task.WaitAsync(ct);
        Answers(h, 2);
        var run = h.RunAsync(60_000);

        h.Keys.Line("go");
        Assert.True(await h.UntilAsync(() => h.Client.Requests.Count == 1, Waits.Bound), "the first turn never started");
        h.Keys.Line("/deploy");
        await Task.Delay(300);
        Assert.Single(h.Client.Requests);
        held.SetResult();
        Assert.True(await h.UntilAsync(() => h.Client.Requests.Count == 2 && h.Saw("done 1"), Waits.Bound), "the queued skill never ran");
        Assert.Equal(SkillInvocation.Message(Held.Skills[0], ""), LastUser(h.Client.Requests[1]));
        h.Keys.Line("/quit");
        await run;
    }

    //each source of a taken name keeps the skill from its command: a built-in in any case, an alias, an extension's command
    [Fact]
    public void A_SKILL_NAMED_AS_A_BUILT_IN_AN_ALIAS_OR_AN_EXTENSION_COMMAND_IS_NOT_INVOKED()
    {
        Skill[] held = [S("Help", SkillPlace.Home), S("exit", SkillPlace.Home), S("card", SkillPlace.Home), S("deploy", SkillPlace.Home)];

        var invocable = Gatto.Repl.Repl.Invocable(held, ["/card"]);

        Assert.Equal(["deploy"], invocable.Select(s => s.Name));
        Assert.Null(Gatto.Repl.Repl.MatchSkill("/exit", invocable));
        Assert.Equal("x", Gatto.Repl.Repl.MatchSkill("/deploy x", invocable)!.Value.Arg);
    }

    //the line under the list leads with what running the skill costs, so a narrow panel cuts the file and not the size
    [Fact]
    public void THE_LINE_UNDER_THE_LIST_LEADS_WITH_THE_BODYS_SIZE() =>
        Assert.StartsWith("body ~", Gatto.Repl.Commands.SkillsPanel.Under(Held.Skills[0], [], listOn: true, Gatto.Terminal.GlyphSet.Ascii), StringComparison.Ordinal);
}
