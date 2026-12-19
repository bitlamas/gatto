using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Gatto.Core.Sandbox;

//the shell's wall on Linux, drawn by bubblewrap. all of the disk can be read, and only the project, the grants and the NuGet folders written. sockets that run commands for others (the desktop bus, Docker, tmux) are hidden
[SupportedOSPlatform("linux")]
internal sealed partial class LinuxSandbox : IDisposable
{
    //the parts of /run a command needs to resolve names, to find NixOS's programs and to read a mounted disk. everything else there is sockets
    private static readonly string[] RunKept =
        ["/run/systemd/resolve", "/run/NetworkManager", "/run/resolvconf", "/run/connman", "/run/netconfig", "/run/nscd", "/run/current-system",
         "/run/booted-system", "/run/opengl-driver", "/run/opengl-driver-32", "/run/ostree-booted", "/run/media"];

    private static readonly string[] Graphics = ["/dev/dri", "/dev/kfd", "/dev/nvidia0", "/dev/nvidiactl", "/dev/nvidia-uvm", "/dev/nvidia-modeset"];

    //each names a socket the sandbox hides, so a program would try it and fail in a way that reads like a fault
    private static readonly string[] Dropped =
        ["DBUS_SESSION_BUS_ADDRESS", "DBUS_SYSTEM_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY", "TMUX", "TMUX_PANE", "TMP", "TEMP"];

    //the loader reads these before bwrap draws anything, and a project's own library there would run outside, so bwrap starts without them and the command gets them back
    private static readonly string[] Loader = ["LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT"];

    public const string Missing = "sandbox did not start: it needs bubblewrap (the bwrap program), which your package manager has";

    private readonly string _bwrap;

    public string Project { get; }
    public string Temp { get; }
    public IReadOnlyList<string> Roots { get; }

    private LinuxSandbox(string bwrap, string project, string temp, IReadOnlyList<string> roots) =>
        (_bwrap, Project, Temp, Roots) = (bwrap, project, temp, roots);

    //null and the reason when the wall can't be drawn, so nothing ever runs half confined. bwrap is looked up once, since a child can write a program into the project
    public static LinuxSandbox? Start(string cwd, string home, IReadOnlyList<string> grants, IReadOnlyList<string> caches, string? bwrap, out string? didNotStart)
    {
        var project = Landed(SandboxProject.Of(cwd));
        var asked = new List<string> { project };
        asked.AddRange(grants.Select(Landed));
        asked.AddRange(caches.Where(Directory.Exists).Select(Landed));
        didNotStart = HomeReached(project, asked, home);
        if (didNotStart is not null) return null;
        if (bwrap is null) { didNotStart = Missing; return null; }
        if (asked.Any(r => Under(Landed(bwrap), r))) { didNotStart = $"sandbox did not start: {bwrap} is in a folder the sandbox can write"; return null; }

        //a folder inside another is already writable, and binding it again would follow a link a child put in its place
        var roots = asked.Distinct(StringComparer.Ordinal).Where(r => !asked.Any(o => o != r && Under(r, o))).ToList();
        var box = new LinuxSandbox(bwrap, project, Directory.CreateTempSubdirectory("gatto-sandbox-").FullName, roots);
        didNotStart = box.Probe(home);
        if (didNotStart is null) return box;
        box.Dispose();
        return null;
    }

    //the folders .NET keeps its packages and downloads in, the same two the Windows sandbox opens
    public static string[] Caches()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Set(string name, string otherwise) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } set ? Path.GetFullPath(set) : otherwise;
        return [Set("NUGET_PACKAGES", Path.Combine(profile, ".nuget", "packages")),
            Set("NUGET_HTTP_CACHE_PATH", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NuGet"))];
    }

    private static string? HomeReached(string project, List<string> roots, string home)
    {
        if (home.Length == 0) return null;
        var at = Landed(home);
        if (project == at) return $"sandbox did not start: {project} is gatto's own folder";
        if (Under(project, at)) return $"sandbox did not start: {project} is inside gatto's own folder";
        return roots.Find(r => Under(at, r)) is { } holds ? $"sandbox did not start: {holds} holds gatto's own folder" : null;
    }

    //one command through the wall, which answers whether it stands: bwrap may be there and the system refuse it, as Ubuntu and some containers do
    private string? Probe(string home)
    {
        var outside = home.Length > 0 && Directory.Exists(home) ? Landed(home) : Path.GetDirectoryName(Project) ?? Project;
        var psi = Tools.ShellTool.StartInfo("test ! -w \"$GATTO_SANDBOX_PROBE\" && test ! -w /etc && : > /tmp/probe && rm /tmp/probe", Project);
        psi.Environment["GATTO_SANDBOX_PROBE"] = outside;
        try
        {
            using var proc = Launch(psi);
            proc.StandardInput.Close();
            if (!proc.WaitForExit(10_000))
            {
                proc.Kill(entireProcessTree: true);
                return "sandbox did not start: bwrap gave no answer";
            }
            if (proc.ExitCode == 0) return null;
            var said = proc.StandardError.ReadToEnd().Trim().Split('\n')[0];
            return said.Length > 0 ? $"sandbox did not start: this system refused it ({said})" : "sandbox did not start: a write outside the project was not refused";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return $"sandbox did not start: {ex.Message}";
        }
    }

    //the same command behind the wall. the mounts are laid in order, so the folders come after the private /tmp and /run they may sit in
    internal ProcessStartInfo Wrap(ProcessStartInfo offPath)
    {
        var psi = offPath;
        var inner = new List<string> { psi.FileName };
        inner.AddRange(psi.ArgumentList);
        var args = new List<string>
        {
            "--die-with-parent", "--new-session", "--unshare-pid", "--unshare-ipc",
            "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc",
        };
        void Mount(string how, string from, string to) { args.Add(how); args.Add(from); args.Add(to); }
        foreach (var device in Graphics) Mount("--dev-bind-try", device, device);
        Mount("--bind", Temp, "/tmp");
        if (Directory.Exists("/var/tmp")) Mount("--bind", Temp, "/var/tmp");
        args.AddRange(["--tmpfs", "/run"]);
        foreach (var kept in RunKept) Mount("--ro-bind-try", kept, kept);
        if (psi.Environment.TryGetValue("XDG_RUNTIME_DIR", out var runtime) && runtime is not null && runtime.StartsWith("/run/", StringComparison.Ordinal))
            args.AddRange(["--dir", runtime]);
        var agent = psi.Environment.TryGetValue("SSH_AUTH_SOCK", out var sock) && sock is { Length: > 0 } ? sock : null;   //git push needs it, and it runs no command
        foreach (var socket in Sockets(agent)) Mount("--ro-bind", "/dev/null", socket);
        foreach (var root in Roots) Mount("--bind", root, root);
        if (agent is not null) Mount("--ro-bind-try", agent, agent);
        foreach (var name in Loader)
            if (psi.Environment.TryGetValue(name, out var value) && value is not null)
            {
                Mount("--setenv", name, value);
                psi.Environment.Remove(name);
            }
        foreach (var name in Dropped) psi.Environment.Remove(name);
        psi.Environment["TMPDIR"] = "/tmp";
        args.AddRange(["--chdir", Landed(psi.WorkingDirectory), "--"]);
        psi.WorkingDirectory = "/";
        psi.FileName = _bwrap;
        psi.ArgumentList.Clear();
        foreach (var arg in args.Concat(inner)) psi.ArgumentList.Add(arg);
        return psi;
    }

    //the listening sockets outside /run and /tmp, such as Docker Desktop's in the user's folder. a read-only disk doesn't stop a connection
    private IEnumerable<string> Sockets(string? agent)
    {
        string[] lines;
        try { lines = File.ReadAllLines("/proc/net/unix"); }
        catch (Exception) { return []; }
        return lines.Skip(1)
            .Select(l => SocketPath().Match(l) is { Success: true } m ? m.Groups[1].Value : "")
            .Where(p => p.StartsWith('/') && p != agent && !p.StartsWith("/var/lib/sss/", StringComparison.Ordinal))   //sssd's answers who the user is
            .Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
            .Where(p => File.Exists(p) && Landed(p) is var at && at == p && !Hidden.Any(h => Under(p, h)) && !Roots.Any(r => Under(p, r)));
    }

    private static readonly string[] Hidden = ["/run", "/tmp", "/var/tmp", "/dev", "/proc"];

    //seven columns, then the path. the flags column holds 00010000 on a socket that listens
    [GeneratedRegex(@"^\S+ \S+ \S+ 00010000 \S+ \S+\s+\d+ (/.*)$")]
    private static partial Regex SocketPath();

    public Process Launch(ProcessStartInfo offPath) => Starter.Start(Wrap(offPath));

    //bwrap dies with the thread that started it, and the pool retires its threads. every start runs on one thread that lasts as long as gatto
    private static class Starter
    {
        private sealed record Ask(ProcessStartInfo Info, TaskCompletionSource<Process> Answer);

        private static readonly BlockingCollection<Ask> Asks = Open();

        private static BlockingCollection<Ask> Open()
        {
            var asks = new BlockingCollection<Ask>();
            new Thread(() =>
            {
                foreach (var ask in asks.GetConsumingEnumerable())
                    try { ask.Answer.SetResult(Process.Start(ask.Info)!); }
                    catch (Exception ex) { ask.Answer.SetException(ex); }
            }) { IsBackground = true, Name = "gatto sandbox starter" }.Start();
            return asks;
        }

        public static Process Start(ProcessStartInfo info)
        {
            var ask = new Ask(info, new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously));
            Asks.Add(ask);
            return ask.Answer.Task.GetAwaiter().GetResult();
        }
    }

    private static string Landed(string folder)
    {
        var full = Path.GetFullPath(folder);
        return Path.TrimEndingDirectorySeparator(Loop.Permissions.FinalPath.OnDisk(full) ?? full);
    }

    private static bool Under(string path, string root) =>
        path == root || path.StartsWith(root.EndsWith('/') ? root : root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public void Dispose()
    {
        try { Directory.Delete(Temp, recursive: true); }
        catch (Exception) { }   //the system clears its temp folder
    }
}
