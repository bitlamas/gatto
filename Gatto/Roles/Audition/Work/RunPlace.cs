using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Gatto.Core;
using Gatto.Core.Sandbox;

namespace Gatto.Roles.Audition.Work;

//the two folders of one run: the one under the home that keeps what it left, and the root its tasks run in, which goes with the run
[SupportedOSPlatform("windows")]
internal sealed partial class RunPlace : IDisposable
{
    private readonly string _runs;

    public string Folder { get; }
    public string Root { get; }

    //a run that reached no turn leaves nothing behind
    public bool Measured { get; set; }

    //the first write that failed here, and no turn is lost to it
    public string? NotWritten { get; private set; }

    private RunPlace(string runs, string folder, string root) => (_runs, Folder, Root) = (runs, folder, root);

    //a model reads the path it works in, so no part of it says what the run is for
    internal static string Parent => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "gatto", "tasks");

    //the folder comes first, so a home that can't take it is known before a server loads
    public static RunPlace Make(string homePath, string model, DateTimeOffset started, string? scratchParent = null)
    {
        var runs = Path.Combine(homePath, "audition", "work");
        var folder = Free(Path.Combine(runs, $"{started.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}-{Unsafe().Replace(model, "-")}"));
        try
        {
            Directory.CreateDirectory(folder);
            var parent = Directory.CreateDirectory(scratchParent ?? Parent).FullName;
            Sweep(parent);
            return new RunPlace(runs, folder, SandboxGrants.ProcessTemp(parent));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Remove(folder);
            throw new GattoConfigException($"the run's folder could not be made: {ex.Message.TrimEnd('.')}. Nothing was measured.");
        }
    }

    private static string Free(string folder)
    {
        var free = folder;
        for (var n = 2; Directory.Exists(free); n++) free = $"{folder}-{n}";
        return free;
    }

    //a root whose process is gone is what a killed run left. any live process keeps its own, a run can sit inside a host with another name
    private static void Sweep(string parent)
    {
        foreach (var dir in Directory.EnumerateDirectories(parent))
            if (RootName().Match(Path.GetFileName(dir)) is { Success: true } name && int.TryParse(name.Groups[1].Value, CultureInfo.InvariantCulture, out var pid) && !Lives(pid, name.Groups[2].Value)) Remove(dir);
    }

    private static bool Lives(int pid, string start)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) == start;
        }
        catch (Win32Exception) { return true; }   //an elevated process hides its start
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    public void Write(string name, string text) => Try(() =>
    {
        var path = Path.Combine(Folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    });

    //the list is made again from the folders there are, so a failure here costs no run anything. the failure, or null
    public string? WriteList()
    {
        try
        {
            File.WriteAllText(Path.Combine(_runs, IndexPage.FileName), IndexPage.Html(IndexPage.Runs(_runs)));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    //copies what a turn left, never a move, which would bring the sandbox's label into the home. a note for each thing the copy left out
    public IReadOnlyList<string> Keep(string turn, string work, long bound)
    {
        List<string> notes = [];
        var copied = 0L;
        Try(() => Copy(new DirectoryInfo(work), Path.Combine(Folder, RunRecord.Artifacts(turn))));
        return notes;

        //false once the bound is met. a link is not followed, it can lead back here or out
        bool Copy(DirectoryInfo from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var entry in from.EnumerateFileSystemInfos("*", Everything).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                var name = Path.GetRelativePath(work, entry.FullName);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) notes.Add($"{name} is a link and was not copied");
                else if (entry is DirectoryInfo folder)
                {
                    if (!Copy(folder, Path.Combine(to, entry.Name))) return false;
                }
                else if (entry is FileInfo file)
                {
                    try
                    {
                        if (copied + file.Length > bound)
                        {
                            notes.Add($"the copy of the files stopped after {WorkWords.Number(copied)} bytes");
                            return false;
                        }
                        copied += file.CopyTo(Path.Combine(to, entry.Name)).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes.Add($"{name} could not be copied"); }   //something the model left running still holds it
                }
            }
            return true;
        }
    }

    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    //a child that was told to end can hold its folder for a moment more, and no delete takes a read-only file
    public static void Remove(string folder)
    {
        for (var tries = 0; Directory.Exists(folder) && tries < 20; tries++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tries > 0) Thread.Sleep(50);
                Writable(folder);
            }
        }
    }

    private static void Writable(string folder)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", walk))
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes = FileAttributes.Normal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Try(Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { NotWritten ??= ex.Message; }
    }

    public void Dispose()
    {
        Remove(Root);
        if (!Measured) Remove(Folder);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"^(\d+)-(\d{14})$")]
    private static partial Regex RootName();
}
