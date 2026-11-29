namespace Gatto.Core.Home;

//what a folder named .gatto or profile belongs to: a project, a gatto home, or a home's profile folder
public enum FolderOwner { None, Project, Home, Profile }

//the kind and the .gatto or profile folder the walk found, null with None
public sealed record OwnerOf(FolderOwner Kind, string? Folder);

//the one place that names a project's gatto folder, says whose folder a path is in, and writes the file that keeps it out of git
public static class GattoFolder
{
    public const string Name = ".gatto";

    //everything in a project's folder stays out of git but the skills a project shares, the file itself included
    public const string ProjectIgnore = "*\n!skills/\n!skills/**\n";

    //a home's profile folder holds only what gatto wrote, so all of it stays out of git
    public const string ProfileIgnore = "*\n";

    private const string ProfileName = "profile";
    private const string ConfigName = "gatto.json";
    private const string IgnoreName = ".gitignore";

    //the walk starts at the path's parent, so a caller hands a path inside the folder it means. a home is told by the file it holds, never by its path
    public static OwnerOf Owner(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            for (var dir = Path.GetDirectoryName(full); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals(Name, StringComparison.OrdinalIgnoreCase))
                    return new OwnerOf(File.Exists(Path.Combine(dir, ConfigName)) ? FolderOwner.Home : FolderOwner.Project, dir);
                if (name.Equals(ProfileName, StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(dir) is { } parent && File.Exists(Path.Combine(parent, ConfigName)))
                    return new OwnerOf(FolderOwner.Profile, dir);
            }
        }
        catch (Exception) { }
        return new OwnerOf(FolderOwner.None, null);
    }

    //the launch folder's own gatto folder, or the home's profile when that folder is a home. a null home is the environment's
    public static string DataFor(string launchFolder, string? home = null)
    {
        var own = Path.Combine(Path.GetFullPath(launchFolder), Name);
        return Owner(Path.Combine(own, ConfigName)).Kind == FolderOwner.Home
            ? Path.Combine(Path.GetFullPath(home ?? GattoHome.Resolve()), ProfileName)
            : own;
    }

    //writes the ignore file when absent or empty, never over one with content. a failure is swallowed so the caller's write goes on
    public static void EnsureIgnore(string path)
    {
        var owner = Owner(path);
        var text = owner.Kind switch
        {
            FolderOwner.Project => ProjectIgnore,
            FolderOwner.Profile => ProfileIgnore,
            _ => null,
        };
        if (text is null || owner.Folder is null) return;
        var target = Path.Combine(owner.Folder, IgnoreName);
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            var present = new FileInfo(target);
            if (present.Exists && present.Length > 0) return;
            if (present.Exists) File.Delete(target);
            File.WriteAllText(temp, text, new System.Text.UTF8Encoding(false));
            File.Move(temp, target, overwrite: false);
        }
        catch (Exception) { }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception) { }
        }
    }
}
