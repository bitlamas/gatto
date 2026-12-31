using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Gatto.Core.Sandbox;

//the mode for this process: off until a door turns it on, then built once and kept until exit, whatever /new, /role or a resume do
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
public sealed class SandboxState(string cwd, string home, IReadOnlyList<string> grants,
    string? nugetFolder = null, string? httpCache = null, string? tempParent = null,   //the three folders are the machine's own unless a test names its own
    Func<int, string, bool>? live = null) : IDisposable   //whether a pid and start stamp name a gatto still running, the process table unless a test answers
{
    public bool On { get; private set; }

    //what turned it on: the --sandbox flag, gatto.json, the project's settings file, or /sandbox on
    public string? Source { get; private set; }

    //the line said instead of the consent line when a folder refused the grant, null otherwise
    public string? DidNotStart { get; private set; }

    public string? Project { get; private set; }

    //the child's TEMP and TMP, one folder per process, deleted at exit
    public string? Temp { get; private set; }

    internal SafeAccessTokenHandle? Token { get; private set; }

    //every folder this process planted, which the refusal note reads paths against and the end of the session unplants
    public IReadOnlyList<string> Roots { get; private set; } = [];

    //the NuGet folder, its http cache and the temp parent, the 3 roots every sandboxed gatto writes through, the temp parent last
    private string[] _shared = [];

    //one kill-on-close job per sandboxed child, held until gatto ends, so a child's background process lives as long as gatto and no longer
    private readonly List<SandboxNative.JobHandle> _jobs = [];

    internal IReadOnlyList<SandboxNative.JobHandle> Jobs { get { lock (_jobs) return [.. _jobs]; } }

    //a job whose processes have all ended is closed here, so a long session holds one handle per child still running
    [SupportedOSPlatform("windows")]
    internal void Hold(SandboxNative.JobHandle job)
    {
        lock (_jobs)
        {
            _jobs.RemoveAll(held =>
            {
                if (!SandboxNative.QueryInformationJobObject(held, SandboxNative.JobObjectBasicAccountingInformation, out var info,
                        System.Runtime.InteropServices.Marshal.SizeOf<SandboxNative.JobBasicAccounting>(), IntPtr.Zero)
                    || info.ActiveProcesses > 0) return false;
                held.Dispose();
                return true;
            });
            _jobs.Add(job);
        }
    }

    public const string ResidueLine = "sandbox: labels left by an earlier session removed";

    //the folders a start would plant, by path alone, since a launch with the mode off must not make them
    [SupportedOSPlatform("windows")]
    private IEnumerable<string> PlantedSet()
    {
        var parent = tempParent ?? SandboxGrants.TempParentPath();
        string[] own = [SandboxGrants.Project(cwd), .. grants.Select(Path.GetFullPath)];
        return SandboxGrants.AnotherRuns(parent, live)   //another gatto with the mode on still writes through the 3 shared roots
            ? own
            : [.. own, nugetFolder ?? SandboxGrants.NuGetPath(), httpCache ?? SandboxGrants.NuGetHttpCachePath(), parent];
    }

    //read on the roots alone, so a launch with nothing left says nothing and waits on nothing
    public bool HasResidue() => OperatingSystem.IsWindows() && _scratch is null && SandboxGrants.Residue(PlantedSet()).Count > 0;

    //a root still holding the label is what a killed gatto leaves, removed before anything plants, whether the mode turns on or not
    public string? RemoveResidue()
    {
        if (!OperatingSystem.IsWindows() || _scratch is not null) return null;
        var left = SandboxGrants.Residue(PlantedSet());
        if (left.Count == 0) return null;
        foreach (var root in left)
        {
            try { SandboxGrants.Unplant(root); }
            catch (SandboxPlantException ex) { return $"sandbox: labels left by an earlier session were not all removed: {ex.Folder} ({ex.Message})"; }
            catch (System.ComponentModel.Win32Exception ex) { return $"sandbox: labels left by an earlier session were not all removed: {root} ({ex.Message})"; }
        }
        return ResidueLine;
    }

    //once on it stays on. a folder that cannot take the grant leaves the mode off and the session runs unsandboxed with that said
    public bool TurnOn(string source)
    {
        if (On) return true;
        if (_scratch is not null && !OperatingSystem.IsWindows())
        {
            DidNotStart = "sandbox did not start: the audition's works on Windows only";   //a scratch folder is not a project, so the project's wall would open too much
            return false;
        }
        if (OperatingSystem.IsLinux()) return TurnOnLinux(source);
        if (!OperatingSystem.IsWindows()) return false;
        if (_scratch is { } root) return TurnOnScratch(root, source);
        if (HomeReached() is { } reached)
        {
            DidNotStart = reached;
            return false;
        }
        var token = SandboxToken.Create();
        try
        {
            var parent = tempParent ?? SandboxGrants.TempParent();
            SandboxGrants.Sweep(parent);
            string[] shared = [nugetFolder ?? SandboxGrants.NuGet(), httpCache ?? SandboxGrants.NuGetHttpCache(), parent];
            var folders = SandboxGrants.PlantAll(cwd, grants, home, shared[0], shared[1], parent);
            Temp = SandboxGrants.ProcessTemp(parent);
            Roots = folders;
            _shared = shared;
            Project = folders[0];
            Token = token;
            Source = source;
            DidNotStart = null;
            return On = true;
        }
        catch (SandboxPlantException ex)
        {
            token.Dispose();
            DidNotStart = $"sandbox did not start: {ex.Folder} could not take the grant ({ex.Message})";
            return false;
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    //the wall bubblewrap draws, null until the mode is on and on Windows always
    private LinuxSandbox? _linux;

    [SupportedOSPlatform("linux")]
    private bool TurnOnLinux(string source)
    {
        string[] caches = nugetFolder is null && httpCache is null ? LinuxSandbox.Caches() : [.. new[] { nugetFolder, httpCache }.OfType<string>()];
        _linux = LinuxSandbox.Start(cwd, home, grants, caches, PathTool.Find("bwrap"), out var reason, tempParent: tempParent);
        DidNotStart = reason;
        if (_linux is null) return false;
        (Project, Temp, Roots, Source) = (_linux.Project, _linux.Temp, [.. _linux.Roots, _linux.Temp], source);
        return On = true;
    }

    //a command behind the wall, started where it lives as long as gatto
    [SupportedOSPlatform("linux")]
    internal System.Diagnostics.Process LaunchLinux(System.Diagnostics.ProcessStartInfo offPath) =>
        (_linux ?? throw new InvalidOperationException("the sandbox is not on")).Launch(offPath);

    [SupportedOSPlatform("windows")]
    private bool TurnOnScratch(string root, string source)
    {
        var token = SandboxToken.Create();
        try
        {
            SandboxGrants.PlantScratch(root, _scratchPlant);
            Temp = Path.Combine(root, "tmp");
            Roots = [root];
            Project = root;
            Token = token;
            Source = source;
            DidNotStart = null;
            return On = true;
        }
        catch (SandboxPlantException ex)
        {
            token.Dispose();
            DidNotStart = $"sandbox did not start: {ex.Folder} could not take the grant ({ex.Message})";
            return false;
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    //the line for a start that would put the label on gatto's own folder, null when no planted folder holds it and the project is outside it
    [SupportedOSPlatform("windows")]
    private string? HomeReached()
    {
        if (home.Length == 0) return null;
        var homeAt = Landed(home);
        var project = SandboxGrants.Project(cwd);
        var projectAt = Landed(project);
        if (string.Equals(projectAt, homeAt, StringComparison.OrdinalIgnoreCase)) return $"sandbox did not start: {project} is gatto's own folder";
        if (projectAt.StartsWith(homeAt, StringComparison.OrdinalIgnoreCase)) return $"sandbox did not start: {project} is inside gatto's own folder";
        string[] planted = [project, nugetFolder ?? SandboxGrants.NuGetPath(), httpCache ?? SandboxGrants.NuGetHttpCachePath(),
            tempParent ?? SandboxGrants.TempParentPath(), .. grants.Select(Path.GetFullPath)];
        foreach (var folder in planted)
            if (homeAt.StartsWith(Landed(folder), StringComparison.OrdinalIgnoreCase)) return $"sandbox did not start: {folder} holds gatto's own folder";
        return null;
    }

    //where a folder lands on disk with one trailing separator, its own text when the disk gives no answer
    private static string Landed(string folder)
    {
        var full = Path.GetFullPath(folder);
        var at = Gatto.Core.Loop.Permissions.FinalPath.OnDisk(full) ?? full;
        return at.EndsWith(Path.DirectorySeparatorChar) ? at : at + Path.DirectorySeparatorChar;
    }

    //what turning the mode on and /sandbox say, in one sentence a user reads at a glance
    public string Line => On ? OnLine(x11Open: OperatingSystem.IsLinux() && _linux is { ShutsAbstract: false }) : DidNotStart ?? "sandbox off";

    //a wall that cannot shut the sockets with no file names the one a command can do most with, the screen it can type into
    internal static string OnLine(bool x11Open) =>
        "sandbox on: the shell tool and derivatives cannot write outside the project folder, excluding folders in sandbox.grants and the NuGet cache."
        + (x11Open ? " X11 stays reachable on this system." : "");

    //the mode cannot be turned off inside the process, so /sandbox off names what turned it on
    public string OffRefusal => $"sandbox stays on: turned on by {Source}";

    //a session's child runs a project script whatever the machine's policy, since the planted label reads the project as the internet zone
    internal IReadOnlyDictionary<string, string> ChildEnvironment { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PSExecutionPolicyPreference"] = "Bypass" };

    public bool Scratch => _scratch is not null;

    private readonly string? _scratch;
    private readonly Action<string>? _scratchPlant;

    //the scratch state keeps no home and no grants: the root alone is ever planted
    private SandboxState(string root, IReadOnlyDictionary<string, string>? childEnvironment, Action<string>? plant) : this(root, "", [])
    {
        _scratch = Path.GetFullPath(root);
        _scratchPlant = plant;
        ChildEnvironment = childEnvironment is null ? new Dictionary<string, string>() : new Dictionary<string, string>(childEnvironment, StringComparer.OrdinalIgnoreCase);
    }

    public static SandboxState ForScratch(string root, IReadOnlyDictionary<string, string>? childEnvironment = null) => new(root, childEnvironment, null);

    internal static SandboxState ForScratchPlantedBy(string root, Action<string> plant) => new(root, null, plant);

    //the end of the session, after the screen is restored: nothing is said, and a root that keeps its label is found by the next launch
    public void Dispose()
    {
        if (OperatingSystem.IsLinux()) _linux?.Dispose();
        if (!OperatingSystem.IsWindows()) return;
        Token?.Dispose();
        //closing a job ends every process still in it, before the TEMP and the labels go
        lock (_jobs)
        {
            foreach (var job in _jobs) job.Dispose();
            _jobs.Clear();
        }
        if (_scratch is null && Temp is { } temp)
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception) { }   //a file a child still holds stays for the next start's sweep
        //the shared roots keep their label while another gatto with the mode on still writes through them, the last to close takes it
        string[] kept = _shared.Length > 0 && SandboxGrants.AnotherRuns(_shared[^1], live) ? _shared : [];
        foreach (var root in Roots.Where(r => !kept.Contains(r, StringComparer.OrdinalIgnoreCase)))
            try { SandboxGrants.Unplant(root); }
            catch (Exception ex) when (ex is SandboxPlantException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
        Roots = [];
    }
}
