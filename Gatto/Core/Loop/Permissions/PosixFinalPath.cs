namespace Gatto.Core.Loop.Permissions;

//the answer of FinalPath on a unix disk: each segment is read in turn and every link followed, as the kernel does when a tool opens the path
internal static class PosixFinalPath
{
    //the kernel's own limit, past which a path is a loop
    private const int MaxLinks = 40;

    //takes a full path with no dots in it. a name not there yet is kept as text, and a link that leads to nothing is unopened
    public static (string? Final, bool Unopened) Resolve(string full)
    {
        //the flag says a segment came out of a link, so a missing one means a dead link and not a file still to be written
        var left = new Stack<(string Name, bool FromLink)>();
        Push(left, full, fromLink: false);
        var current = "/";
        var links = 0;
        while (left.TryPop(out var segment))
        {
            //only a link's target can hold dots, and they climb from where the link stands on disk
            if (segment.Name == ".") continue;
            if (segment.Name == "..") { current = Path.GetDirectoryName(current) ?? "/"; continue; }
            var next = Path.Combine(current, segment.Name);
            if (RoleWriteLimit.OnDisk(next) is not { } found)
            {
                if (segment.FromLink) return (null, true);
                return (Path.Combine([next, .. left.Select(s => s.Name)]), false);
            }
            if (!RoleWriteLimit.IsLink(found)) { current = next; continue; }
            if (++links > MaxLinks || new FileInfo(next).LinkTarget is not { Length: > 0 } target) return (null, true);
            if (target[0] == '/') current = "/";
            Push(left, target, fromLink: true);
        }
        return (current, false);
    }

    private static void Push(Stack<(string, bool)> left, string path, bool fromLink)
    {
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) left.Push((name, fromLink));
    }
}
