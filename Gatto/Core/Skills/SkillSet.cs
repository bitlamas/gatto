namespace Gatto.Core.Skills;

//where a skill's folder sits, gatto's own two and the other harness's three
public enum SkillPlace { Home, Project, Parent, ClaudeHome, ClaudeProject, ClaudeParent }

//one skill the session holds, Path being its SKILL.md and Folder the folder beside it
public sealed record Skill(
    string Name, string Description, string Body, string Path, string Folder, SkillPlace Place, DateTime CreatedUtc,
    IReadOnlyList<string> OtherKeys, bool FolderIsLink);

//a folder that is not a skill, with the words its row of /skills says
public sealed record NotSkill(string Folder, SkillPlace Place, string Reason);

//one read of every place, the one set the list, the commands, /skills and the gate use
public sealed record SkillSet(IReadOnlyList<Skill> Skills, IReadOnlyList<NotSkill> NotSkills)
{
    public static readonly SkillSet Empty = new([], []);
}
