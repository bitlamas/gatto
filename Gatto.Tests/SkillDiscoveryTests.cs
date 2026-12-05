using Gatto.Core.Skills;

namespace Gatto.Tests;

//the places in their order, the name a first place wins, and each folder that is not a skill as a row with its reason
public sealed class SkillDiscoveryTests : IDisposable
{
    private readonly string _top = Directory.CreateTempSubdirectory("gatto-skills-").FullName;
    private string Home => Path.Combine(_top, "home");
    private string Profile => Path.Combine(_top, "profile");
    private string Cwd => Path.Combine(_top, "work", "proj");

    public SkillDiscoveryTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Profile);
        Directory.CreateDirectory(Cwd);
    }

    public void Dispose() => Links.Remove(_top);

    private static string Skill(string skillsDir, string folder, string text, DateTime? created = null)
    {
        var dir = Path.Combine(skillsDir, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, SkillDiscovery.FileName), text);
        if (created is { } c) Directory.SetCreationTimeUtc(dir, c);
        return dir;
    }

    private string HomeSkills => Path.Combine(Home, "skills");
    private string ProjectSkills => Path.Combine(Cwd, ".gatto", "skills");
    private string ClaudeHomeSkills => Path.Combine(Profile, ".claude", "skills");
    private string ClaudeProjectSkills => Path.Combine(Cwd, ".claude", "skills");

    private SkillSet Read(bool compat = false) => SkillDiscovery.Read(Home, Profile, Cwd, compat, parents: false);

    [Fact]
    public void A_SKILL_IN_THE_HOME_AND_ONE_IN_THE_PROJECT_ARE_READ_WITH_THEIR_PLACES()
    {
        var home = Skill(HomeSkills, "deploy", "---\ndescription: ship it\n---\nsteps");
        var project = Skill(ProjectSkills, "lint", "---\ndescription: check it\n---\nsteps");

        var set = Read();

        Assert.Equal([("deploy", SkillPlace.Home), ("lint", SkillPlace.Project)], set.Skills.Select(s => (s.Name, s.Place)));
        Assert.Equal(Path.Combine(home, "SKILL.md"), set.Skills[0].Path);
        Assert.Equal(project, set.Skills[1].Folder);
        Assert.Empty(set.NotSkills);
    }

    [Fact]
    public void THE_FIRST_PLACE_WINS_A_NAME_EVEN_WHEN_THE_SECOND_PLACES_FOLDER_IS_OLDER()
    {
        var winner = Skill(HomeSkills, "review", "---\ndescription: home\n---\nb", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        var loser = Skill(ProjectSkills, "Review", "---\ndescription: project\n---\nb", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var set = Read();

        Assert.Equal("home", Assert.Single(set.Skills).Description);
        var row = Assert.Single(set.NotSkills);
        Assert.Equal(loser, row.Folder);
        Assert.Equal("same name as " + Path.Combine(winner, "SKILL.md"), row.Reason);
    }

    [Fact]
    public void EACH_FOLDER_THAT_IS_NOT_A_SKILL_IS_A_ROW_WITH_ITS_REASON()
    {
        Directory.CreateDirectory(Path.Combine(HomeSkills, "no-file"));
        Skill(HomeSkills, "empty", "");
        Skill(HomeSkills, "unclosed", "---\nname: x\n");
        Skill(HomeSkills, "broken", "---\n- item\n---\nbody");
        Skill(HomeSkills, "two words", "body");
        Directory.CreateDirectory(Path.Combine(HomeSkills, "folder-file", "SKILL.md"));

        var rows = Read().NotSkills.ToDictionary(n => Path.GetFileName(n.Folder), n => n.Reason);

        Assert.Equal("not read: no SKILL.md", rows["no-file"]);
        Assert.Equal("not read: SKILL.md is empty", rows["empty"]);
        Assert.Equal("not read: the frontmatter has no closing line", rows["unclosed"]);
        Assert.Equal("not read: the frontmatter does not parse", rows["broken"]);
        Assert.Equal("not read: its name cannot be typed as a command", rows["two words"]);
        Assert.Equal("not read: no SKILL.md", rows["folder-file"]);
    }

    [Fact]
    public void A_PLACE_REPLACED_BY_A_FILE_IS_A_ROW()
    {
        File.WriteAllText(HomeSkills, "not a folder");

        var row = Assert.Single(Read().NotSkills);

        Assert.Equal(HomeSkills, row.Folder);
        Assert.Equal("not read: the folder cannot be listed", row.Reason);
    }

    [FileLinkFact]
    public void A_SKILL_MD_THAT_IS_A_LINK_IS_A_ROW_WHATEVER_ITS_TARGET()
    {
        var dir = Path.Combine(HomeSkills, "linked");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "real.md"), "---\nname: linked\n---\nbody");
        Links.FileLink(Path.Combine(dir, "SKILL.md"), Path.Combine(dir, "real.md"));

        var row = Assert.Single(Read().NotSkills);

        Assert.Equal("not read: SKILL.md is a link", row.Reason);
    }

    [Fact]
    public void A_SKILL_MD_DIRECTLY_IN_SKILLS_IS_NOT_A_SKILL()
    {
        Directory.CreateDirectory(HomeSkills);
        File.WriteAllText(Path.Combine(HomeSkills, "SKILL.md"), "---\nname: loose\n---\nbody");

        var set = Read();

        Assert.Empty(set.Skills);
        Assert.Empty(set.NotSkills);
    }

    [Fact]
    public void THE_OTHER_HARNESS_FOLDERS_ARE_READ_ONLY_UNDER_COMPAT()
    {
        Skill(ClaudeHomeSkills, "theirs-home", "body");
        Skill(ClaudeProjectSkills, "theirs-project", "body");

        Assert.Empty(Read(compat: false).Skills);
        Assert.Equal([("theirs-home", SkillPlace.ClaudeHome), ("theirs-project", SkillPlace.ClaudeProject)],
            Read(compat: true).Skills.Select(s => (s.Name, s.Place)));
    }

    [Fact]
    public void A_FOLDER_THAT_IS_A_JUNCTION_IS_READ_AND_MARKED()
    {
        var target = Path.Combine(_top, "elsewhere");
        Skill(target, "kept", "body");
        Directory.CreateDirectory(HomeSkills);
        Links.Junction(Path.Combine(HomeSkills, "kept"), Path.Combine(target, "kept"));

        var skill = Assert.Single(Read().Skills);

        Assert.True(skill.FolderIsLink);
    }

    [Fact]
    public void A_PLACE_REACHED_TWICE_IS_READ_ONCE()
    {
        var home = Path.Combine(Cwd, ".gatto");
        Skill(Path.Combine(home, "skills"), "once", "body");

        var set = SkillDiscovery.Read(home, Profile, Cwd, compat: false, parents: false);

        Assert.Equal(SkillPlace.Home, Assert.Single(set.Skills).Place);
        Assert.Empty(set.NotSkills);
    }

    [Fact]
    public void A_PATH_THAT_CANNOT_BE_READ_DOES_NOT_THROW_OUT_OF_READ()
    {
        Skill(ProjectSkills, "fine", "body");

        var set = SkillDiscovery.Read("bad\0home", Profile, Cwd, compat: false, parents: false);

        Assert.Equal("fine", Assert.Single(set.Skills).Name);
    }

    private string Above(int levels) => Enumerable.Range(0, levels).Aggregate(Cwd, (d, _) => Path.GetDirectoryName(d)!);

    [Fact]
    public void A_PARENTS_SKILL_IS_READ_ONLY_WITH_THE_SETTING_AND_THE_NEAREST_FOLDER_WINS_A_NAME()
    {
        Skill(Path.Combine(Above(1), ".gatto", "skills"), "near", "---\ndescription: near one\n---\nb");
        Skill(Path.Combine(Above(2), ".gatto", "skills"), "near", "---\ndescription: far one\n---\nb");
        Skill(Path.Combine(Above(1), ".gatto", "skills"), "shared", "---\ndescription: the parent's\n---\nb");
        Skill(ProjectSkills, "shared", "---\ndescription: the launch folder's\n---\nb");

        Assert.DoesNotContain(SkillDiscovery.Read(Home, Profile, Cwd, compat: false, parents: false).Skills, s => s.Place == SkillPlace.Parent);
        var on = SkillDiscovery.Read(Home, Profile, Cwd, compat: false, parents: true);

        Assert.Equal("near one", on.Skills.Single(s => s.Name == "near").Description);
        Assert.Equal(SkillPlace.Parent, on.Skills.Single(s => s.Name == "near").Place);
        Assert.Equal("the launch folder's", on.Skills.Single(s => s.Name == "shared").Description);
        Assert.Equal(2, on.NotSkills.Count(n => n.Reason.StartsWith("same name as ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_LAUNCH_FOLDER_UNDER_THE_PROFILE_READS_THE_HOME_ONCE()
    {
        var profile = Path.Combine(_top, "user");
        var home = Path.Combine(profile, ".gatto");
        var cwd = Path.Combine(profile, "code", "proj");
        Directory.CreateDirectory(cwd);
        Skill(Path.Combine(home, "skills"), "mine", "body");

        var set = SkillDiscovery.Read(home, profile, cwd, compat: false, parents: true);
        //the walk climbs past this tree to the drive root, through the real profile's home, so only rows under the tree count
        bool Ours(string path) => path.StartsWith(_top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(SkillPlace.Home, Assert.Single(set.Skills, s => Ours(s.Path)).Place);
        Assert.DoesNotContain(set.NotSkills, n => Ours(n.Folder));
    }
}
