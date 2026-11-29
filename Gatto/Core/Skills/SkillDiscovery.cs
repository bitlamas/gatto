namespace Gatto.Core.Skills;

//the one read of the skill folders, made wherever the context files are read from disk. it never throws: a fault on a folder is that folder's row
public static class SkillDiscovery
{
    public const string FileName = "SKILL.md";
    public const string NotRead = "not read: ";
    public const string NoFile = "no SKILL.md";
    public const string IsLink = "SKILL.md is a link";
    public const string NoTime = "the folder's creation time cannot be read";
    public const string Unlisted = "the folder cannot be listed";

    //the row of a folder whose name an earlier place already holds
    public static string SameName(string winnerPath) => "same name as " + winnerPath;

    //the places in the order a name is won: gatto's home, the launch folder, its parents nearest first, then the other harness's under compat
    public static SkillSet Read(string home, string profile, string cwd, bool compat, bool parents)
    {
        var places = new List<(string Dir, SkillPlace Place)> { (Path.Combine(home, "skills"), SkillPlace.Home) };
        var launch = Path.GetFullPath(cwd);
        places.Add((Path.Combine(launch, Gatto.Core.Home.GattoFolder.Name, "skills"), SkillPlace.Project));
        if (parents) places.AddRange(Parents(launch).Select(p => (Path.Combine(p, Gatto.Core.Home.GattoFolder.Name, "skills"), SkillPlace.Parent)));
        if (compat)
        {
            places.Add((Path.Combine(profile, ".claude", "skills"), SkillPlace.ClaudeHome));
            places.Add((Path.Combine(launch, ".claude", "skills"), SkillPlace.ClaudeProject));
            if (parents) places.AddRange(Parents(launch).Select(p => (Path.Combine(p, ".claude", "skills"), SkillPlace.ClaudeParent)));
        }

        var skills = new List<Skill>();
        var notSkills = new List<NotSkill>();
        var won = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, place) in places)
        {
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)); }
            catch (Exception) { continue; }
            if (!seen.Add(full)) continue;
            ReadPlace(full, place, skills, notSkills, won);
        }
        return new SkillSet(skills, notSkills);
    }

    private static IEnumerable<string> Parents(string launch)
    {
        for (var d = Directory.GetParent(launch); d is not null; d = d.Parent) yield return d.FullName;
    }

    private static void ReadPlace(string dir, SkillPlace place, List<Skill> skills, List<NotSkill> notSkills, Dictionary<string, string> won)
    {
        string[] children;
        try
        {
            if (!Directory.Exists(dir))
            {
                //a place that is a file exists and cannot be listed, a place that is not there is no place
                if (File.Exists(dir)) notSkills.Add(new NotSkill(dir, place, NotRead + Unlisted));
                return;
            }
            children = Directory.GetDirectories(dir);
        }
        catch (Exception)
        {
            notSkills.Add(new NotSkill(dir, place, NotRead + Unlisted));
            return;
        }
        Array.Sort(children, StringComparer.OrdinalIgnoreCase);
        foreach (var child in children)
        {
            try { ReadFolder(child, place, skills, notSkills, won); }
            catch (Exception) { notSkills.Add(new NotSkill(child, place, NotRead + NoFile)); }
        }
    }

    private static void ReadFolder(string folder, SkillPlace place, List<Skill> skills, List<NotSkill> notSkills, Dictionary<string, string> won)
    {
        var file = Path.Combine(folder, FileName);
        FileAttributes? attributes;
        try { attributes = File.GetAttributes(file); }
        catch (FileNotFoundException) { attributes = null; }
        catch (DirectoryNotFoundException) { attributes = null; }
        if (attributes is not { } a || (a & FileAttributes.Directory) != 0)
        {
            notSkills.Add(new NotSkill(folder, place, NotRead + NoFile));
            return;
        }
        //a linked SKILL.md is never read, whatever its target, so a folder cannot hand in a file from elsewhere
        if ((a & FileAttributes.ReparsePoint) != 0)
        {
            notSkills.Add(new NotSkill(folder, place, NotRead + IsLink));
            return;
        }

        var parsed = SkillFile.Parse(File.ReadAllText(file), Path.GetFileName(folder), out var reason);
        if (parsed is null)
        {
            notSkills.Add(new NotSkill(folder, place, NotRead + reason));
            return;
        }
        if (won.TryGetValue(parsed.Name, out var winner))
        {
            notSkills.Add(new NotSkill(folder, place, SameName(winner)));
            return;
        }

        DateTime created;
        bool folderIsLink;
        try
        {
            created = Directory.GetCreationTimeUtc(folder);
            folderIsLink = (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            notSkills.Add(new NotSkill(folder, place, NotRead + NoTime));
            return;
        }
        won[parsed.Name] = file;
        skills.Add(new Skill(parsed.Name, parsed.Description, parsed.Body, file, folder, place, created, parsed.OtherKeys, folderIsLink));
    }
}
