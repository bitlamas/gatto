using System.Diagnostics;
using System.Runtime.InteropServices;
using Gatto.Core.Loop.Permissions;
using Gatto.Tests.Support;

namespace Gatto.Tests;

//each case on a real disk object in a temp folder, since the answer is Windows' own and a fake would test nothing
public sealed class FinalPathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-final-").FullName;

    public void Dispose() => Links.Remove(_root);

    private string Dir(params string[] segments)
    {
        var path = Path.Combine([_root, .. segments]);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void A_JUNCTION_ANSWERS_ITS_TARGET()
    {
        var real = Dir("real");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var link = Links.Junction(Path.Combine(_root, "j"), real);

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(Path.Combine(link, "x.txt")), ignoreCase: true);
        Assert.Equal(real, FinalPath.OnDisk(link), ignoreCase: true);
    }

    [Fact]
    public void A_JUNCTION_WHOSE_TARGET_RUNS_THROUGH_A_SECOND_JUNCTION_ANSWERS_THE_LAST_TARGET()
    {
        var real = Dir("real", "sub");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var second = Links.Junction(Path.Combine(_root, "j2"), Path.Combine(_root, "real"));
        var first = Links.Junction(Path.Combine(_root, "j1"), Path.Combine(second, "sub"));

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(Path.Combine(first, "x.txt")), ignoreCase: true);
    }

    [Fact]
    public void A_PATH_NOT_THERE_YET_UNDER_A_JUNCTION_IS_ANSWERED_BY_THE_TARGET()
    {
        var real = Dir("real");
        var link = Links.Junction(Path.Combine(_root, "j"), real);

        Assert.Equal(Path.Combine(real, "new", "deeper", "f.txt"),
            FinalPath.OnDisk(Path.Combine(link, "new", "deeper", "f.txt")), ignoreCase: true);
    }

    [WindowsFact]
    public void A_STREAM_ON_A_FILE_REACHED_THROUGH_A_JUNCTION_IS_THE_FILE()
    {
        var real = Dir("real");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var link = Links.Junction(Path.Combine(_root, "j"), real);

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(Path.Combine(link, "x.txt") + ":s"), ignoreCase: true);
        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(Path.Combine(link, "x.txt") + "::$DATA"), ignoreCase: true);
    }

    [FileLinkFact]
    public void A_FILE_LINK_ANSWERS_ITS_TARGET()
    {
        var real = Dir("real");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var link = Links.FileLink(Path.Combine(_root, "l.txt"), Path.Combine(real, "x.txt"));

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(link), ignoreCase: true);
    }

    [FileLinkFact]
    public void A_STREAM_ON_A_FILE_LINK_IS_THE_TARGET()
    {
        if (!OperatingSystem.IsWindows()) return;   //a colon is a letter of the name elsewhere
        var real = Dir("real");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var link = Links.FileLink(Path.Combine(_root, "l.txt"), Path.Combine(real, "x.txt"));

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(link + ":s"), ignoreCase: true);
    }

    [ShortNameFact]
    public void A_SHORT_NAME_ANSWERS_THE_LONG_ONE()
    {
        var real = Dir("a-long-folder-name-for-short");
        File.WriteAllText(Path.Combine(real, "x.txt"), "x");
        var shortName = Links.ShortName(real);
        Assert.NotEqual(real, shortName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(Path.Combine(real, "x.txt"), FinalPath.OnDisk(Path.Combine(shortName, "x.txt")), ignoreCase: true);
    }

    [Fact]
    public void A_JUNCTION_WHOSE_TARGET_IS_MISSING_ANSWERS_NULL()
    {
        var link = Links.Junction(Path.Combine(_root, "dead"), Path.Combine(_root, "notyet"));

        Assert.Null(FinalPath.OnDisk(link));
        Assert.Null(FinalPath.OnDisk(Path.Combine(link, "a", "b.txt")));
    }

    [Fact]
    public void A_JUNCTION_WHOSE_TARGET_IS_MISSING_IS_UNOPENED_AND_A_PATH_NOT_THERE_YET_IS_NOT()
    {
        var link = Links.Junction(Path.Combine(_root, "dead"), Path.Combine(_root, "notyet"));
        var real = Dir("real");

        Assert.True(FinalPath.Unopened(link));
        Assert.True(FinalPath.Unopened(Path.Combine(link, "a", "b.txt")));
        Assert.False(FinalPath.Unopened(real));
        Assert.False(FinalPath.Unopened(Path.Combine(real, "new", "f.txt")));
        Assert.False(FinalPath.Unopened(@"\\192.0.2.1\share\file.txt"));
    }

    [Fact]
    public void A_FILE_ANOTHER_HANDLE_HOLDS_WITH_NO_SHARING_IS_NOT_UNOPENED()
    {
        var path = Path.Combine(Dir("real"), "held.txt");
        File.WriteAllText(path, "x");
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.False(FinalPath.Unopened(path));
    }

    [FileLinkFact]
    public void A_FILE_LINK_WHOSE_TARGET_IS_MISSING_IS_UNOPENED() =>
        Assert.True(FinalPath.Unopened(Links.FileLink(Path.Combine(_root, "dead.txt"), Path.Combine(_root, "notyet.txt"))));

    [WindowsFact]
    public void AN_ENTRY_THAT_OPENS_AND_NAMES_NO_FINAL_PATH_IS_NOT_UNOPENED_AND_ONE_WHOSE_OPEN_FAILS_IS()
    {
        var real = Dir("real");

        Assert.Equal(((string?)null, false), FinalPath.Walk(real, _ => (true, null)));
        Assert.Equal(((string?)null, true), FinalPath.Walk(real, _ => (false, null)));
    }

    [FileLinkFact]
    public void A_FILE_LINK_WHOSE_TARGET_IS_MISSING_ANSWERS_NULL()
    {
        var link = Links.FileLink(Path.Combine(_root, "dead.txt"), Path.Combine(_root, "notyet.txt"));

        Assert.Null(FinalPath.OnDisk(link));
    }

    [Fact]
    public void A_PATH_PAST_260_CHARACTERS_UNDER_A_JUNCTION_ANSWERS_ITS_TARGET()
    {
        var real = Dir("real");
        var link = Links.Junction(Path.Combine(_root, "j"), real);
        var tail = Path.Combine(Enumerable.Range(0, 8).Select(i => new string((char)('a' + i), 40)).ToArray());
        Directory.CreateDirectory(Path.Combine(real, tail));
        var through = Path.Combine(link, tail, "f.txt");
        Assert.True(through.Length > 260);

        Assert.Equal(Path.Combine(real, tail, "f.txt"), FinalPath.OnDisk(through), ignoreCase: true);
    }

    [WindowsTheory]
    [InlineData(@"\\.\pipe\gatto-final-none")]
    [InlineData(@"\\.\COM1")]
    [InlineData(@"\\?\GLOBALROOT\Device\Null")]
    public void A_PIPE_OR_A_DEVICE_ANSWERS_NULL(string path) => Assert.Null(FinalPath.OnDisk(path));

    //an open of a share connects to its host, which a check that runs before anyone is asked must never do. the addresses are documentation ranges, so an open would wait out a connection
    [WindowsTheory]
    [InlineData(@"\\192.0.2.1\share\file.txt")]
    [InlineData(@"\\?\UNC\198.51.100.7\share\file.txt")]
    [InlineData(@"\\203.0.113.9@443\DavWWWRoot\file.txt")]
    public void A_SHARE_ANSWERS_NULL_WITHOUT_AN_OPEN(string path)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(FinalPath.OnDisk(path));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"the answer took {timer.Elapsed}, the time of a connection");
    }

    [Fact]
    public void A_PATH_UNDER_NOTHING_THAT_EXISTS_KEEPS_ITS_TEXT_UNDER_THE_NEAREST_ANCESTOR()
    {
        Assert.Equal(Path.Combine(_root, "a", "b", "c.txt"), FinalPath.OnDisk(Path.Combine(_root, "a", "b", "c.txt")), ignoreCase: true);
    }
}

//the subst case alone joins the drive collection, so it cannot take the letter another class mounted
[Collection(SubstDriveCollection.Name)]
public sealed class FinalPathSubstTests
{
    [FreeLetterFact]
    public void A_SUBSTITUTED_DRIVE_ANSWERS_THE_FOLDER_BEHIND_IT()
    {
        using var subst = SubstRoot.Mount();
        var dir = subst.Dir("a");
        File.WriteAllText(Path.Combine(dir, "x.txt"), "x");

        Assert.Equal(Path.Combine(subst.Backing, "a", "x.txt"), FinalPath.OnDisk(Path.Combine(dir, "x.txt")), ignoreCase: true);
    }
}

//a file link needs a privilege or developer mode, so a machine that cannot make one skips the test by name
public sealed class FileLinkFactAttribute : FactAttribute
{
    public FileLinkFactAttribute()
    {
        if (!Links.CanMakeFileLink()) Skip = "this machine cannot make a file link without a privilege it does not hold";
    }
}

//a volume with short names off has none to resolve
public sealed class ShortNameFactAttribute : FactAttribute
{
    public ShortNameFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = OsFacts.Windows;
        else if (!Links.HasShortNames()) Skip = "the temp volume makes no 8.3 short names";
    }
}

//subst needs a letter nothing holds
public sealed class FreeLetterFactAttribute : FactAttribute
{
    public FreeLetterFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = OsFacts.Windows; return; }
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        if (!Enumerable.Range('D', 23).Any(c => !used.Contains((char)c))) Skip = "no drive letter is free for subst";
    }
}

//junctions and file links made through cmd, which needs no privilege for a junction
internal static class Links
{
    internal static string Junction(string link, string target) =>
        OperatingSystem.IsWindows() ? Make($"/J \"{link}\" \"{target}\"", link) : Directory.CreateSymbolicLink(link, target).FullName;

    internal static string FileLink(string link, string target) =>
        OperatingSystem.IsWindows() ? Make($"\"{link}\" \"{target}\"", link) : File.CreateSymbolicLink(link, target).FullName;

    private static string Make(string args, string link)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink " + args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        made.WaitForExit();
        if (made.ExitCode != 0) throw new InvalidOperationException("mklink " + args + " failed: " + made.StandardError.ReadToEnd());
        return link;
    }

    internal static bool CanMakeFileLink()
    {
        var dir = Directory.CreateTempSubdirectory("gatto-linkprobe-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "t"), "");
            try { File.CreateSymbolicLink(Path.Combine(dir, "l"), Path.Combine(dir, "t")); return true; }
            catch (Exception) { return false; }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    internal static bool HasShortNames()
    {
        var dir = Directory.CreateTempSubdirectory("gatto-shortprobe-").FullName;
        try
        {
            var probe = Path.Combine(dir, "a-long-folder-name-for-short");
            Directory.CreateDirectory(probe);
            return !string.Equals(ShortName(probe), probe, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    internal static string ShortName(string path)
    {
        var buffer = new char[1024];
        var n = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return n == 0 ? path : new string(buffer, 0, (int)n);
    }

    //links are removed before the tree, so a delete never walks into a target
    internal static void Remove(string root)
    {
        if (!Directory.Exists(root)) return;
        Unlink(root);
        Directory.Delete(root, recursive: true);
    }

    private static void Unlink(string folder)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                if ((attributes & FileAttributes.Directory) != 0) Unlink(entry);
            }
            else if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(entry);
            else File.Delete(entry);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, [Out] char[] shortPath, uint length);
}
