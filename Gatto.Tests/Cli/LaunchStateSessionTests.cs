using Gatto.Cli;
using Gatto.Cli.Launch;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Core.Session;

namespace Gatto.Tests.Cli;

//the launch state names the session it is handed or the store's live one, and remembers neither, so a /new that never commits leaves no id behind
public class LaunchStateSessionTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-launch-session-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-launch-session-cwd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    private LaunchState Launched(SessionStore store)
    {
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", "generalist.json"), "{\"model\":\"test-model\"}");
        var modelDir = Path.Combine(_home, "models", "test-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"), """{"files":[{"path":"m.gguf","active":true}],"port":1235,"context":8192}""");
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"}""");
        var config = GattoConfig.Load(_home);
        var state = new LaunchState(new ParsedArgs("launch", null, null, "", false, false), config, _home, _cwd,
            Path.Combine(_home, "roles"), Path.Combine(_home, "models"), config.Endpoints, null, null, new WarningSink(_ => { }),
            false, [], Gatto.Terminal.GlyphSet.Unicode, sessionOf: () => store.Identity);
        var res = state.ResolveRole("generalist");
        state.Role = res.Role;
        state.Model = res.Model;
        state.Endpoint = res.Endpoint;
        state.EndpointName = res.EndpointName;
        state.ModelString = res.ModelString;
        state.Comp = res.Comp;
        return state;
    }

    //a /new composes with the identity it is about to start, and when its rotation never commits the next compaction names the session still live
    [Fact]
    public void A_NEW_THAT_NEVER_COMMITS_LEAVES_THE_NEXT_COMPOSITION_NAMING_THE_LIVE_SESSION()
    {
        var store = new SessionStore(_home, _cwd);
        var state = Launched(store);
        var live = store.Identity.IdText;

        var next = store.NewIdentity();
        var forNext = state.RecomposeSystem(next).Text;
        var compaction = state.RecomposeSystem().Text;

        Assert.NotEqual(live, next.IdText);
        Assert.EndsWith($"This is session {next.IdText}.", forNext, StringComparison.Ordinal);
        Assert.EndsWith($"This is session {live}.", compaction, StringComparison.Ordinal);
        Assert.StartsWith("You are test-model, running through gatto, a local agent harness, on ", state.Comp.SystemText, StringComparison.Ordinal);
    }

    //once the store starts the planned identity, a composition with no argument names it, the file and the prompt agree
    [Fact]
    public void A_COMMITTED_NEW_IS_THE_SESSION_THE_NEXT_COMPOSITION_NAMES()
    {
        var store = new SessionStore(_home, _cwd);
        var state = Launched(store);

        var next = store.NewIdentity();
        state.RecomposeSystem(next);
        store.StartNew(next);

        Assert.Equal(next, store.Identity);
        Assert.EndsWith($"This is session {next.IdText}.", state.RecomposeSystem().Text, StringComparison.Ordinal);
    }

    private readonly string _profile = Directory.CreateTempSubdirectory("gatto-launch-session-profile-").FullName;

    private void Skill(string skillsDir, string name, string description = "does it")
    {
        var dir = Path.Combine(skillsDir, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\ndescription: {description}\n---\nbody");
    }

    private string HomeSkills => Path.Combine(_home, "skills");

    //a launch that commits through the helper every committing site uses, with the user's folder a temp one
    private LaunchState Committed(SessionStore store, string configExtra = "", bool bare = false,
        List<(string Extension, Func<ContextRequest, string?> Provider)>? providers = null)
    {
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", "generalist.json"), "{\"model\":\"test-model\"}");
        var modelDir = Path.Combine(_home, "models", "test-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"), """{"files":[{"path":"m.gguf","active":true}],"port":1235,"context":8192}""");
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{\"endpoints\":{\"local\":{}},\"defaults\":{\"local\":{\"model\":\"test-model\"}},\"default_endpoint\":\"local\"" + configExtra + "}");
        var config = GattoConfig.Load(_home);
        var state = new LaunchState(new ParsedArgs("launch", null, null, "", false, false), config, _home, _cwd,
            Path.Combine(_home, "roles"), Path.Combine(_home, "models"), config.Endpoints, null, null, new WarningSink(_ => { }),
            false, [], Gatto.Terminal.GlyphSet.Unicode, bare: bare, sessionOf: () => store.Identity, contextProviders: providers, profile: _profile);
        var res = state.ResolveRole("generalist");
        state.Role = res.Role;
        state.Model = res.Model;
        state.Endpoint = res.Endpoint;
        state.EndpointName = res.EndpointName;
        state.ModelString = res.ModelString;
        state.Commit(res.Comp, res.Skills);
        return state;
    }

    //the flag the tools and the hooks of an extension read, so its block follows it at the next composition and its provider is not called while off
    [Fact]
    public void AN_EXTENSION_TURNED_OFF_IN_THE_SESSION_GIVES_NO_BLOCK_AT_THE_NEXT_COMPOSITION()
    {
        const string block = "NOTES BLOCK 3f1a";
        var calls = 0;
        var state = Committed(new SessionStore(_home, _cwd), providers: [("notes", _ => { calls++; return block; })]);
        Assert.Contains(block, state.Comp.SystemText, StringComparison.Ordinal);

        state.Armed.Set("notes", false);
        Assert.DoesNotContain(block, state.RecomposeSystem().Text, StringComparison.Ordinal);
        Assert.Equal(1, calls);

        state.Armed.Set("notes", true);
        Assert.Contains(block, state.RecomposeSystem().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_SKILL_DROPPED_IN_IS_ABSENT_UNTIL_A_RECOMPOSE_AND_A_COMPOSITION_THAT_DOES_NOT_COMMIT_MOVES_NOTHING()
    {
        Skill(HomeSkills, "first");
        var state = Committed(new SessionStore(_home, _cwd));
        var held = state.Skills;
        Skill(HomeSkills, "second");

        Assert.DoesNotContain("- second:", state.Comp.SystemText, StringComparison.Ordinal);
        state.ResolveRole("generalist");
        state.ComposeChild(state.Role);
        state.ComposeChild(state.Role with { Model = "test-model" });
        Assert.Same(held, state.Skills);

        var recomposed = state.RecomposeSystem().Text;

        Assert.Contains("- second: does it", recomposed, StringComparison.Ordinal);
        Assert.Equal(["first", "second"], state.Skills.Skills.Select(s => s.Name));
        Assert.Equal(["first", "second"], state.LastListedSkills.Select(r => r.Name));
        Assert.Equal("2", state.LastSystemParts!.Single(p => p.Label == "skills").Detail);
    }

    [Fact]
    public void A_CHILD_ON_EACH_BRANCH_COMPOSES_NO_LIST()
    {
        Skill(HomeSkills, "first");
        var state = Committed(new SessionStore(_home, _cwd));

        Assert.Contains("## Skills", state.Comp.SystemText, StringComparison.Ordinal);
        foreach (var called in new[] { state.Role with { Model = null }, state.Role with { Model = "test-model" } })
        {
            var (comp, _) = state.ComposeChild(called);
            Assert.DoesNotContain("## Skills", comp.SystemText, StringComparison.Ordinal);
            Assert.Empty(comp.ListedSkills);
        }
    }

    //a recompose records the new prompt and never replaces Comp, which carries the level the user set
    [Fact]
    public void A_RECOMPOSE_KEEPS_THE_EFFORT_THE_USER_SET()
    {
        var state = Committed(new SessionStore(_home, _cwd));
        state.Comp = state.Comp with { Thinking = Gatto.Roles.Models.ThinkingLevel.High };

        var composed = state.RecomposeSystem();

        Assert.Equal(Gatto.Roles.Models.ThinkingLevel.High, state.Comp.Thinking);
        Assert.Equal("high", composed.Baseline!.Thinking.Level);
    }

    [Fact]
    public void LIST_FALSE_COMPOSES_NO_BLOCK_AND_THE_SET_IS_STILL_HELD()
    {
        Skill(HomeSkills, "first");
        var state = Committed(new SessionStore(_home, _cwd), ",\"skills\":{\"list\":false}");

        Assert.DoesNotContain("## Skills", state.Comp.SystemText, StringComparison.Ordinal);
        Assert.Empty(state.LastListedSkills);
        Assert.Equal("first", Assert.Single(state.Skills.Skills).Name);
    }

    //the compat that decides the other harness's folders is the effective one at the launch folder, which a project file can turn on
    [Fact]
    public void A_PROJECT_FILE_THAT_TURNS_COMPAT_ON_BRINGS_BOTH_OTHER_HARNESS_PLACES_IN()
    {
        Skill(Path.Combine(_profile, ".claude", "skills"), "theirs-home");
        Skill(Path.Combine(_cwd, ".claude", "skills"), "theirs-project");

        var off = Committed(new SessionStore(_home, _cwd));
        Assert.Empty(off.Skills.Skills);
        Assert.Empty(off.Skills.NotSkills);

        File.WriteAllText(Path.Combine(_cwd, ".gatto.json"), """{"context_files":{"compat":true}}""");
        var on = Committed(new SessionStore(_home, _cwd));
        Assert.Equal([Gatto.Core.Skills.SkillPlace.ClaudeHome, Gatto.Core.Skills.SkillPlace.ClaudeProject], on.Skills.Skills.Select(s => s.Place));
    }

    [Fact]
    public void A_RAW_ROLE_LISTS_NOTHING_AND_ITS_PANEL_SAYS_THE_SEAT_GETS_NO_LIST()
    {
        Skill(HomeSkills, "first");
        var state = Committed(new SessionStore(_home, _cwd));
        state.Role = state.Role with { Raw = true };

        state.RecomposeSystem();

        Assert.Empty(state.LastListedSkills);
        Assert.Equal("not listed, this seat gets no list", Gatto.Repl.Commands.SkillsPanel.Label(state.Skills.Skills[0], state.LastListedSkills, listOn: true));
    }

    [Fact]
    public void A_BARE_PREFIX_HOLDS_HOME_SKILLS_ONLY_AND_COUNTS_ONLY_THEM_AS_LEFT_OUT()
    {
        Skill(Path.Combine(_cwd, ".gatto", "skills"), "project-one");
        for (var i = 0; i < 20; i++) Skill(HomeSkills, $"home-{i:00}", new string('d', 300));
        var state = Committed(new SessionStore(_home, _cwd), bare: true);

        Assert.All(state.Skills.Skills, s => Assert.Equal(Gatto.Core.Skills.SkillPlace.Home, s.Place));
        Assert.DoesNotContain("project-one", state.Comp.SystemText, StringComparison.Ordinal);
        var listed = state.LastListedSkills.Count;
        Assert.InRange(listed, 1, 19);
        Assert.Contains($"[{20 - listed} more skill", state.Comp.SystemText, StringComparison.Ordinal);
    }
}
