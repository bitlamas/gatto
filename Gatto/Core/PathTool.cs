namespace Gatto.Core;

//a helper program looked up on PATH, since distributions keep their programs in different folders (NixOS and Guix have no /usr/bin at all)
internal static class PathTool
{
    public static string? Find(string name) => Find(name, Environment.GetEnvironmentVariable("PATH"));

    //a relative entry is skipped, it would run whatever the project folder holds
    internal static string? Find(string name, string? path) =>
        (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathRooted)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(Runs);

    private static bool Runs(string file)
    {
        try { return File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
