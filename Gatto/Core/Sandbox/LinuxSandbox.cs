using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Gatto.Core.Sandbox;

//the shell's wall on Linux, drawn by bubblewrap. all of the disk can be read, and only the project, the grants and the NuGet folders written. the sockets of programs that run commands for others (the desktop bus, Docker, tmux) are hidden
[SupportedOSPlatform("linux")]
internal sealed partial class LinuxSandbox : IDisposable
{
    //the parts of /run a command needs to resolve names, to find NixOS's programs and to read a mounted disk. everything else there is sockets
    private static readonly string[] RunKept =
        ["/run/systemd/resolve", "/run/NetworkManager", "/run/resolvconf", "/run/connman", "/run/netconfig", "/run/nscd", "/run/current-system",
         "/run/booted-system", "/run/opengl-driver", "/run/opengl-driver-32", "/run/ostree-booted", "/run/media"];

    //a superuser's command keeps every power unless told otherwise, and with them it remounts the disk. these three let it use files it does not own and nothing more
    private static readonly string[] SuperuserKeeps = ["CAP_DAC_OVERRIDE", "CAP_CHOWN", "CAP_FOWNER"];

    //the kernel's own settings, which belong to the superuser as files do. one of them names a program the kernel runs outside
    private static readonly string[] KernelSettings = ["/proc/sys", "/proc/sysrq-trigger", "/proc/irq", "/proc/bus"];

    //folders WSL shares with its other systems, where Docker Desktop and the screen listen under names this system's own list does not show
    private static readonly string[] WslShared = ["/mnt/wsl", "/mnt/wslg"];

    private static readonly string[] Graphics = ["/dev/dri", "/dev/kfd", "/dev/nvidia0", "/dev/nvidiactl", "/dev/nvidia-uvm", "/dev/nvidia-modeset"];

    //each names a socket the sandbox hides, so a program would try it and fail in a way that reads like a fault
    private static readonly string[] Dropped =
        ["DBUS_SESSION_BUS_ADDRESS", "DBUS_SYSTEM_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY", "TMUX", "TMUX_PANE", "WSL_INTEROP", "TMP", "TEMP"];

    //the loader reads these before bwrap draws anything, and a project's own library there would run outside, so bwrap starts without them and the command gets them back
    private static readonly string[] Loader = ["LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT"];

    public const string Missing = "sandbox did not start: it needs bubblewrap (the bwrap program), which your package manager has";

    private readonly string _bwrap;
    private readonly bool _superuser;
    private Starter _starter = Starter.Shut;

    public string Project { get; }
    public string Temp { get; }
    public IReadOnlyList<string> Roots { get; }

    //whether the sockets that have no file are shut too, which an older kernel cannot do
    public bool ShutsAbstract => _starter.Scoped;

    private LinuxSandbox(string bwrap, string project, string temp, IReadOnlyList<string> roots, bool superuser) =>
        (_bwrap, Project, Temp, Roots, _superuser) = (bwrap, project, temp, roots, superuser);

    //null and the reason when the wall can't be drawn, so nothing ever runs half confined. bwrap is looked up once, since a child can write a program into the project
    public static LinuxSandbox? Start(string cwd, string home, IReadOnlyList<string> grants, IReadOnlyList<string> caches, string? bwrap, out string? didNotStart, bool? superuser = null, string? tempParent = null)
    {
        var project = Landed(SandboxProject.Of(cwd));
        var asked = new List<string> { project };
        asked.AddRange(grants.Select(Landed));
        asked.AddRange(caches.Where(Directory.Exists).Select(Landed));
        didNotStart = HomeReached(project, asked, home);
        if (didNotStart is not null) return null;
        if (bwrap is null) { didNotStart = Missing; return null; }
        bwrap = Landed(bwrap);   //the program itself and not a link to it, since a link in the project is one a command can point elsewhere
        if (asked.Any(r => Under(bwrap, r))) { didNotStart = $"sandbox did not start: {bwrap} is in a folder the sandbox can write"; return null; }

        //a folder inside another is already writable, and binding it again would follow a link a child put in its place
        var roots = asked.Distinct(StringComparer.Ordinal).Where(r => !asked.Any(o => o != r && Under(r, o))).ToList();
        var temp = tempParent is null ? Directory.CreateTempSubdirectory("gatto-sandbox-").FullName
            : Directory.CreateDirectory(Path.Combine(tempParent, "gatto-sandbox-" + Path.GetRandomFileName()), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        var box = new LinuxSandbox(bwrap, project, temp, roots, superuser ?? Environment.IsPrivilegedProcess);
        didNotStart = box.Probe(home);
        if (didNotStart is not null && box.ShutsAbstract)
        {
            //a bwrap that needs its own privileges cannot have them on the restricted thread. the wall then refuses the writes and leaves a socket with no file open, the screen's among them
            box._starter = Starter.Plain;
            didNotStart = box.Probe(home);
        }
        if (didNotStart is null) return box;
        box.Dispose();
        return null;
    }

    //the folders .NET keeps its packages and downloads in. the second is all of NuGet's own here, since a restore keeps its locks and migrations beside the cache
    public static string[] Caches()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Set(string name, string otherwise) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } set ? Path.GetFullPath(set) : otherwise;
        string[] caches = [Set("NUGET_PACKAGES", Path.Combine(profile, ".nuget", "packages")),
            Set("NUGET_HTTP_CACHE_PATH", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NuGet"))];
        //a first restore makes them, which the wall would refuse. a machine without dotnet gains no folder
        if (PathTool.Find("dotnet") is not null)
            foreach (var cache in caches)
                try { Directory.CreateDirectory(cache); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   //a folder that can't be made is one no restore could write either
        return caches;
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
        var psi = Tools.ShellTool.StartInfo("test ! -w \"$GATTO_SANDBOX_PROBE\" && test ! -w /etc && : > /tmp/probe && rm \"$TMPDIR/probe\"", Project);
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
        if (_superuser)
        {
            args.AddRange(["--cap-drop", "ALL"]);
            foreach (var power in SuperuserKeeps) args.AddRange(["--cap-add", power]);
            foreach (var setting in KernelSettings) Mount("--ro-bind-try", setting, setting);
        }
        foreach (var device in Graphics) Mount("--dev-bind-try", device, device);
        Mount("--bind", Temp, "/tmp");
        if (Directory.Exists("/var/tmp")) Mount("--bind", Temp, "/var/tmp");
        args.AddRange(["--tmpfs", "/run"]);
        foreach (var kept in RunKept) Mount("--ro-bind-try", kept, kept);
        foreach (var shared in WslShared.Where(Directory.Exists)) args.AddRange(["--tmpfs", shared]);
        Mount("--ro-bind-try", "/mnt/wsl/resolv.conf", "/mnt/wsl/resolv.conf");   //where WSL keeps the names of its servers
        if (psi.Environment.TryGetValue("XDG_RUNTIME_DIR", out var runtime) && runtime is not null && runtime.StartsWith("/run/", StringComparison.Ordinal))
            args.AddRange(["--dir", runtime]);
        Mount("--bind", Temp, Temp);   //under its own name as well, so a path a command prints is one the file tools find. TMPDIR can place it in /run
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
        psi.Environment["TMPDIR"] = Temp;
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
            .Select(Landed).Distinct(StringComparer.Ordinal)   //the list holds the path a program was given, which can pass through a link
            .Where(p => File.Exists(p) && p != agent && !Hidden.Any(h => Under(p, h)) && !Roots.Any(r => Under(p, r)));
    }

    private static readonly string[] Hidden = ["/run", "/tmp", "/var/tmp", "/dev", "/proc", .. WslShared];

    //seven columns, then the path. the flags column holds 00010000 on a socket that listens
    [GeneratedRegex(@"^\S+ \S+ \S+ 00010000 \S+ \S+\s+\d+ (/.*)$")]
    private static partial Regex SocketPath();

    public Process Launch(ProcessStartInfo offPath) => _starter.Start(Wrap(offPath));

    //bwrap dies with the thread that started it, and the pool retires its threads. every start runs on one thread that lasts as long as gatto
    private sealed class Starter
    {
        private static readonly Lazy<Starter> ShutOne = new(() => new(true)), PlainOne = new(() => new(false));

        //a limit passes to every thread made from the limited one, and the runtime makes its signal thread with the first program started. a signal asked for here makes it first
        private static readonly PosixSignalRegistration Signals = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => { });

        //a thread that passes its own limit on to what it starts, and one without it. a thread that took half the limit is not used at all
        public static Starter Shut => ShutOne.Value is { Scoped: true } shut ? shut : Plain;
        public static Starter Plain => PlainOne.Value;

        private sealed record Ask(ProcessStartInfo Info, TaskCompletionSource<Process> Answer);

        private readonly BlockingCollection<Ask> _asks = new();

        public bool Scoped { get; }

        private Starter(bool shut)
        {
            GC.KeepAlive(Signals);
            var ready = new TaskCompletionSource<bool>();
            new Thread(() =>
            {
                ready.SetResult(shut && AbstractSockets.Shut());
                foreach (var ask in _asks.GetConsumingEnumerable())
                    try { ask.Answer.SetResult(Process.Start(ask.Info)!); }
                    catch (Exception ex) { ask.Answer.SetException(ex); }
            }) { IsBackground = true, Name = "gatto sandbox starter" }.Start();
            Scoped = ready.Task.GetAwaiter().GetResult();
        }

        public Process Start(ProcessStartInfo info)
        {
            var ask = new Ask(info, new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously));
            _asks.Add(ask);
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
