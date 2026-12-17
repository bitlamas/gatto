using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Gatto.Core.Loop.Permissions;

//where a path lands on disk with every junction and link followed, as Windows answers it, so a name cannot fool a compare of folders
internal static class FinalPath
{
    //the prefixes a raw call takes for a long drive path and a long share path, and the short form of a share
    private const string LongDrive = @"\\?\";
    private const string LongShare = @"\\?\UNC\";
    private const string Share = @"\\";

    //the final path of the nearest ancestor that exists with the rest appended as text, null on any fault. another OS answers with the text
    public static string? OnDisk(string fullPath) => Walk(fullPath).Final;

    //true when the walk stops at an entry that is there and whose open fails, as a link whose target is missing does. false for an entry that opens and names no final path, a share, a fault and another OS
    public static bool Unopened(string fullPath) => Walk(fullPath).Unopened;

    //the walk with its open handed in, so a test answers for a volume that opens an entry and names no final path
    internal static (string? Final, bool Unopened) Walk(string fullPath, Func<string, (bool Opened, string? Final)>? open = null)
    {
        try
        {
            var full = Path.GetFullPath(fullPath);
            if (!OperatingSystem.IsWindows()) return (full, false);
            return Resolve(full, open ?? Opened);
        }
        catch (Exception) { return (null, false); }
    }

    [SupportedOSPlatform("windows")]
    private static (string? Final, bool Unopened) Resolve(string full, Func<string, (bool Opened, string? Final)> open)
    {
        //only a drive or its long form is opened, since this runs before anyone is asked. an open of a share connects to its host, and a pipe or a device acts
        if (LongForm(full) is not { } longForm || Path.GetPathRoot(longForm) is not { Length: > 0 } root) return (null, false);
        var tail = WithoutStream(longForm[root.Length..].Trim('\\'));
        var current = tail.Length == 0 ? root : Path.Combine(root, tail);
        var rest = "";
        while (true)
        {
            var (opened, final) = open(current);
            if (final is not null) return (Joined(Short(final), rest), false);
            //an entry that opened and named no final path is no dead link, so its answer is missing and nothing is refused for it
            if (opened) return (null, false);
            //an entry that is there and cannot be opened answers nothing, so a link whose target is missing is never answered by its parent
            if (AttributesOf(current) is not null) return (null, true);
            var parent = Path.GetDirectoryName(current);
            if (parent is null) return (null, false);
            rest = rest.Length == 0 ? Path.GetFileName(current) : Path.Combine(Path.GetFileName(current), rest);
            current = parent;
        }
    }

    //the path with the prefix a raw call needs for long paths, null for any shape that is not a drive. a share answers null too, so --yes refuses every read in a working folder on one
    private static string? LongForm(string full)
    {
        if (full.StartsWith(LongDrive, StringComparison.Ordinal)) return IsDrive(full, 4) ? full : null;
        return IsDrive(full, 0) ? string.Concat(LongDrive, full) : null;
    }

    private static bool IsDrive(string path, int at) =>
        path.Length >= at + 3 && char.IsAsciiLetter(path[at]) && path[at + 1] == ':' && path[at + 2] == '\\';

    //only the last segment can name a stream, and the answer is the file the stream belongs to
    private static string WithoutStream(string tail)
    {
        var colon = tail.IndexOf(':', tail.LastIndexOf('\\') + 1);
        return colon >= 0 ? tail[..colon] : tail;
    }

    private static string Short(string final)
    {
        if (final.StartsWith(LongShare, StringComparison.OrdinalIgnoreCase)) return string.Concat(Share, final.AsSpan(LongShare.Length));
        return final.StartsWith(LongDrive, StringComparison.Ordinal) ? final[LongDrive.Length..] : final;
    }

    private static string Joined(string final, string rest) => rest.Length == 0 ? final : Path.Combine(final, rest);

    //the entry's own attributes, the link itself and not its target, null when nothing is there
    private static FileAttributes? AttributesOf(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static (bool Opened, string? Final) Opened(string path)
    {
        using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return (false, null);
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) return (true, null);
            if (length < buffer.Length) return (true, new string(buffer, 0, (int)length));
            buffer = new char[length + 1];
        }
    }

    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    //the declaration stays DllImport because LibraryImport needs AllowUnsafeBlocks turned on for the whole project
    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);
}
