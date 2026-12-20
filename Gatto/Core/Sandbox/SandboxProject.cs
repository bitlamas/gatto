namespace Gatto.Core.Sandbox;

internal static class SandboxProject
{
    //the repository root when the folder is inside one, since git add and git commit write there
    public static string Of(string cwd)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(cwd)); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        return Path.GetFullPath(cwd);
    }
}
