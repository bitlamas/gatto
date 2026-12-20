using Gatto.Core.Loop.Permissions;

namespace Gatto.Core.Acquire;

//the disk a path is on. the path's root says it on Windows, and elsewhere every path has the root / and the mounts say it
internal static class Volume
{
    public static string? Of(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) return Path.GetPathRoot(full);
        //a linked folder is on the disk it leads to. a link that leads nowhere is judged where it stands
        return Deepest(FinalPath.OnDisk(full) ?? full, DriveInfo.GetDrives().Select(d => d.Name));
    }

    public static bool Same(string a, string b) => string.Equals(Of(a), Of(b), PathCase.Comparison);

    //the longest mount point that holds the path, so /home wins over / and /mnt/data2 is not inside /mnt/data
    internal static string? Deepest(string full, IEnumerable<string> mounts) =>
        mounts.Where(m => m.Length > 0 && (full == m || full.StartsWith(m, StringComparison.Ordinal) && (m.EndsWith('/') || full[m.Length] == '/')))
            .MaxBy(m => m.Length) ?? Path.GetPathRoot(full);
}
