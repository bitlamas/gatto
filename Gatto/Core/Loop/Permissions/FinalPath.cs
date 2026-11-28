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
    public static string? OnDisk(string fullPath)
    {
        try
        {
            var full = Path.GetFullPath(fullPath);
            if (!OperatingSystem.IsWindows()) return full;
            return Resolve(full);
        }
        catch (Exception) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static string? Resolve(string full)
    {
        //only a drive, its long form or a share is opened, since a pipe or a device acts on an open and this runs before anyone is asked
        if (LongForm(full) is not { } longForm || Path.GetPathRoot(longForm) is not { Length: > 0 } root) return null;
        var tail = WithoutStream(longForm[root.Length..].Trim('\\'));
        var current = tail.Length == 0 ? root : Path.Combine(root, tail);
        var rest = "";
        while (true)
        {
            if (Opened(current) is { } final) return Joined(Short(final), rest);
            //an entry that is there and cannot be opened answers nothing, so a link whose target is missing is never answered by its parent
            if (AttributesOf(current) is not null) return null;
            var parent = Path.GetDirectoryName(current);
            if (parent is null) return null;
            rest = rest.Length == 0 ? Path.GetFileName(current) : Path.Combine(Path.GetFileName(current), rest);
            current = parent;
        }
    }

    //the path with the prefix a raw call needs for long paths, null for any shape that is not a drive or a share
    private static string? LongForm(string full)
    {
        if (full.StartsWith(LongShare, StringComparison.OrdinalIgnoreCase)) return full;
        if (full.StartsWith(LongDrive, StringComparison.Ordinal)) return IsDrive(full, 4) ? full : null;
        if (full.StartsWith(@"\\.\", StringComparison.Ordinal) || full.StartsWith(@"\??\", StringComparison.Ordinal)) return null;
        if (full.StartsWith(Share, StringComparison.Ordinal)) return string.Concat(LongShare, full.AsSpan(2));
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
    private static string? Opened(string path)
    {
        using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[512];
        while (true)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) return null;
            if (length < buffer.Length) return new string(buffer, 0, (int)length);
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
