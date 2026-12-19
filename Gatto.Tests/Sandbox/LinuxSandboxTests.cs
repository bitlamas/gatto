using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;

namespace Gatto.Tests.Sandbox;

//the wall itself, every command through the real shell tool and the real bwrap
public sealed class BwrapFactAttribute : FactAttribute
{
    public BwrapFactAttribute() => Skip = OsFacts.Linux ?? (PathTool.Find("bwrap") is null ? "bubblewrap is not installed" : null);
}

public sealed class LinuxSandboxTests : IDisposable
{
    //beside the test build and not in /tmp, which the sandbox hides, so a refused write is the wall's doing and not a folder that isn't there
    private readonly string _top = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "gatto-wall-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<SandboxState> _states = [];
    private string Folder(params string[] names) => Directory.CreateDirectory(Path.Combine([_top, .. names])).FullName;
    private string Project { get { Folder("proj", ".git"); return Folder("proj"); } }   //its own .git, or the repository of this build would be the project
    private string Outside => Folder("outside");
    private string Home => Folder("user", ".gatto");

    public void Dispose()
    {
        if (OperatingSystem.IsLinux()) foreach (var s in _states) s.Dispose();
        Directory.Delete(_top, recursive: true);
    }

    private sealed class Walled(string cwd, SandboxState box) : IToolContext
    {
        private readonly IToolContext _inner = new TestToolContext(cwd);
        public string Cwd => cwd;
        public string HomePath => _inner.HomePath;
        public IUserPrompter? Prompter => _inner.Prompter;
        public SandboxState? Sandbox => box;
    }

    private SandboxState State(string? cwd = null, params string[] grants)
    {
        var state = new SandboxState(cwd ?? Project, Home, grants, Path.Combine(_top, "none"), Path.Combine(_top, "none"));
        _states.Add(state);
        return state;
    }

    private SandboxState On(params string[] grants)
    {
        var state = State(null, grants);
        Assert.True(state.TurnOn("--sandbox"), state.DidNotStart);
        return state;
    }

    private static async Task<ToolResult> Run(SandboxState box, string command, string? cwd = null, int timeout_ms = 60_000) =>
        await new ShellTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { command, timeout_ms }), new Walled(cwd ?? box.Project!, box), default);

    [BwrapFact]
    public async Task A_WRITE_IN_THE_PROJECT_A_GRANT_AND_TMP_IS_KEPT_AND_ONE_ELSEWHERE_IS_REFUSED_WITH_THE_REASON()
    {
        var shared = Folder("shared");
        var box = On(shared);
        var r = await Run(box, $"echo a > a.txt && echo b > '{shared}/b.txt' && echo c > /tmp/c.txt && cat /tmp/c.txt");
        Assert.Equal("c", r.Text);
        Assert.True(File.Exists(Path.Combine(Project, "a.txt")) && File.Exists(Path.Combine(shared, "b.txt")));
        Assert.False(File.Exists("/tmp/c.txt"));

        foreach (var target in new[] { Outside, Home, Path.GetDirectoryName(Project)! })
        {
            r = await Run(box, $"echo x > '{target}/x.txt'");
            Assert.True(r.IsError);
            Assert.Contains(SandboxRefusal.LinuxWriteLine(Project), r.Text, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(target, "x.txt")));
        }
        File.WriteAllText(Path.Combine(Outside, "read.txt"), "still read");
        Assert.Equal("still read", (await Run(box, $"cat '{Outside}/read.txt'")).Text);
    }

    [BwrapFact]
    public async Task A_PROJECT_IN_TMP_IS_KEPT_WHERE_IT_IS_AND_ITS_NEIGHBOURS_ARE_NOT_THERE()
    {
        var tmp = Directory.CreateTempSubdirectory("gatto-wall-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(tmp, "p")).FullName;
            File.WriteAllText(Path.Combine(tmp, "beside.txt"), "x");
            var box = State(project);
            Assert.True(box.TurnOn("--sandbox"), box.DidNotStart);
            Assert.Equal(project + "\nnone", (await Run(box, "pwd; echo x > a.txt; cat ../beside.txt 2>/dev/null || echo none")).Text);
            Assert.True(File.Exists(Path.Combine(project, "a.txt")));
        }
        finally { Directory.Delete(tmp, recursive: true); }
    }

    [BwrapFact]
    public async Task NO_LINK_RENAME_OR_REMOUNT_OPENS_THE_WALL()
    {
        var box = On();
        File.WriteAllText(Path.Combine(Outside, "keep.txt"), "kept");
        Directory.CreateSymbolicLink(Path.Combine(Project, "out"), Outside);
        foreach (var command in new[]
        {
            "echo x > out/x.txt", "rm -f out/keep.txt", $"mv '{Outside}' '{Outside}2'", $"ln '{Outside}/keep.txt' hard && echo x > hard",
            "mount -o remount,rw /", $"unshare -Urm sh -c 'mount -o remount,rw,bind / && echo x > \"{Outside}/x.txt\"'",
            $"unshare -Urm sh -c 'umount -l /; echo x > \"{Outside}/x.txt\"'", $"mv '{Project}' '{Project}2'",
        })
            await Run(box, command);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(Outside, "keep.txt")));
        Assert.Single(Directory.GetFiles(Outside));
        Assert.True(Directory.Exists(Project));
    }

    //a program outside that runs commands for others would write for the child
    [BwrapFact]
    public async Task THE_WAYS_TO_ASK_A_PROGRAM_OUTSIDE_ARE_SHUT()
    {
        var box = On();
        var target = Path.Combine(Outside, "escaped");
        await Run(box, $"export XDG_RUNTIME_DIR=/run/user/$(id -u); export DBUS_SESSION_BUS_ADDRESS=unix:path=$XDG_RUNTIME_DIR/bus; "
            + $"systemd-run --user --quiet --wait touch '{target}'; tmux new-session -d \"touch '{target}'\"; at now <<< \"touch '{target}'\"; sleep 1");
        Assert.False(File.Exists(target));
        Assert.Equal("", (await Run(box, "ls /run/docker.sock /run/user/*/bus /run/dbus 2>/dev/null; echo -n $DBUS_SESSION_BUS_ADDRESS$DISPLAY$WAYLAND_DISPLAY; true")).Text);
    }

    [BwrapFact]
    public async Task A_LISTENING_SOCKET_ELSEWHERE_ON_THE_DISK_TAKES_NO_CALL_AND_ONE_IN_THE_PROJECT_DOES()
    {
        string[] paths = [Path.Combine(Outside, "s.sock"), Path.Combine(Project, "s.sock")];
        var listeners = paths.Select(p =>
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Bind(new UnixDomainSocketEndPoint(p));
            s.Listen();
            return s;
        }).ToList();
        var box = On();
        string Try(string p) => $"python3 -c \"import socket; socket.socket(socket.AF_UNIX).connect('{p}'); print('open')\"";
        Assert.DoesNotContain("open\n", (await Run(box, Try(paths[0]))).Text + "\n", StringComparison.Ordinal);
        Assert.Equal("open", (await Run(box, Try(paths[1]))).Text);
        listeners.ForEach(l => l.Dispose());
    }

    [BwrapFact]
    public async Task THE_CHILD_SEES_AND_SIGNALS_NO_PROCESS_OUTSIDE_AND_HOLDS_NO_TERMINAL()
    {
        var box = On();
        Assert.Contains("gone", (await Run(box, $"kill -0 {Environment.ProcessId} 2>/dev/null || echo gone; ls /proc/{Environment.ProcessId}/root 2>/dev/null")).Text, StringComparison.Ordinal);
        Assert.Equal("none", (await Run(box, "(: > /dev/tty) 2>/dev/null && echo tty || echo none")).Text);
    }

    [BwrapFact]
    public async Task EXIT_CODES_OUTPUT_TIMEOUTS_AND_THE_NETWORK_READ_AS_WITHOUT_IT()
    {
        var box = On();
        var r = await Run(box, "echo 'ção 猫'; echo bad >&2; exit 3");
        Assert.Equal("ção 猫\n" + ShellTool.StderrMarker + "\nbad\n(exit code 3)", r.Text);
        r = await Run(box, "echo before; sleep 30", timeout_ms: 1000);
        Assert.Equal("command timed out after 1000ms, killed; output so far:\nbefore", r.Text);

        using var server = new TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        Assert.Equal("open", (await Run(box, $"(exec 3<>/dev/tcp/127.0.0.1/{((System.Net.IPEndPoint)server.LocalEndpoint).Port}) && echo open")).Text);
    }

    //the kernel ends the child with the thread that started it, so a start on a pool thread would end a long command early
    [BwrapFact]
    public void A_COMMAND_OUTLIVES_THE_THREAD_THAT_ASKED_FOR_IT()
    {
        var box = On();
        Process? child = null;
        var asker = new Thread(() => child = box.LaunchLinux(ShellTool.StartInfo("sleep 30", Project)));
        asker.Start();
        asker.Join();
        Assert.False(child!.WaitForExit(1_500), "the child ended with the thread");
        child.Kill(entireProcessTree: true);
        Assert.True(child.WaitForExit(5_000));
    }

    [BwrapFact]
    public async Task WHAT_A_COMMAND_LEAVES_RUNNING_ENDS_WITH_IT_AND_THE_MODEL_IS_TOLD()
    {
        var box = On();
        var r = await Run(box, "(sleep 2; touch late.txt) >/dev/null 2>&1 & echo started");
        Assert.Equal("started\n" + SandboxRefusal.EndedLine, r.Text);
        await Task.Delay(3_000);
        Assert.False(File.Exists(Path.Combine(Project, "late.txt")));
        Assert.DoesNotContain("sandbox:", (await Run(box, "true && echo a 2>&1 | cat")).Text, StringComparison.Ordinal);
    }

    //the tree is killed through bwrap, so a detached grandchild must go with it
    [BwrapFact]
    public async Task KILLING_THE_COMMAND_TAKES_A_DETACHED_GRANDCHILD_WITH_IT()
    {
        var box = On();
        using var child = box.LaunchLinux(ShellTool.StartInfo("setsid sh -c 'touch up.txt; sleep 2; touch late.txt' & sleep 30", Project));
        for (var i = 0; i < 50 && !File.Exists(Path.Combine(Project, "up.txt")); i++) await Task.Delay(100);
        Assert.True(File.Exists(Path.Combine(Project, "up.txt")));
        child.Kill(entireProcessTree: true);
        await Task.Delay(3_000);
        Assert.False(File.Exists(Path.Combine(Project, "late.txt")));
    }

    //a library the project holds would load into bwrap itself, outside the wall
    [BwrapFact]
    public void THE_LOADERS_VARIABLES_REACH_THE_COMMAND_AND_NEVER_BWRAP()
    {
        var box = On();
        var psi = ShellTool.StartInfo("true", Project);
        psi.Environment["LD_LIBRARY_PATH"] = Project;
        using var child = box.LaunchLinux(psi);
        child.WaitForExit();
        Assert.False(psi.Environment.ContainsKey("LD_LIBRARY_PATH"));
        Assert.Contains("--setenv LD_LIBRARY_PATH " + Project, string.Join(' ', psi.ArgumentList), StringComparison.Ordinal);
    }

    [BwrapFact]
    public async Task A_FOLDER_IN_THE_REPOSITORY_WRITES_THROUGH_ALL_OF_IT_AND_GIT_COMMITS()
    {
        var sub = Folder("proj", "src");
        Directory.Delete(Path.Combine(Project, ".git"));
        Process.Start(new ProcessStartInfo("git", ["init", "-q", Project]))!.WaitForExit();
        var box = State(sub);
        Assert.True(box.TurnOn("--sandbox"), box.DidNotStart);
        var r = await Run(box, "pwd; echo x > ../x.txt; git add -A && git -c user.name=a -c user.email=a@b commit -qm x && git log --oneline | wc -l", sub);
        Assert.Equal(sub + "\n1", r.Text);
    }

    [BwrapFact]
    public void IT_DOES_NOT_START_WHERE_IT_WOULD_OPEN_GATTOS_OWN_FOLDER()
    {
        foreach (var (cwd, grants) in new (string, string[])[] { (Home, []), (Folder("user", ".gatto", "x"), []), (Folder("user"), []), (Project, [Folder("user")]) })
        {
            var box = State(cwd, grants);
            Assert.False(box.TurnOn("--sandbox"));
            Assert.StartsWith("sandbox did not start: ", box.Line, StringComparison.Ordinal);
            Assert.Contains("gatto's own folder", box.Line, StringComparison.Ordinal);
        }
    }

    [LinuxFact]
    public void THE_AUDITIONS_SCRATCH_NEVER_GETS_THE_PROJECTS_WALL()
    {
        using var box = SandboxState.ForScratch(Folder("scratch"));
        Assert.False(box.TurnOn("audition"));
        Assert.Equal("sandbox did not start: the audition's works on Windows only", box.Line);
    }

    [LinuxFact]
    public void WITHOUT_A_WORKING_BWRAP_IT_SAYS_WHY_AND_STAYS_OFF()
    {
        Assert.Null(LinuxSandbox.Start(Project, Home, [], [], null, out var why));
        Assert.Equal(LinuxSandbox.Missing, why);

        string Fake(string folder, string body)
        {
            var file = Path.Combine(folder, "bwrap");
            File.WriteAllText(file, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return file;
        }
        Assert.Null(LinuxSandbox.Start(Project, Home, [], [], Fake(Outside, "echo 'bwrap: setting up uid map: Permission denied' >&2; exit 1"), out why));
        Assert.Equal("sandbox did not start: this system refused it (bwrap: setting up uid map: Permission denied)", why);
        //one that draws no wall is found out by the probe
        Assert.Null(LinuxSandbox.Start(Project, Home, [], [], Fake(Outside, "while [ \"$1\" != -- ]; do shift; done; shift; exec \"$@\""), out why));
        Assert.Equal("sandbox did not start: a write outside the project was not refused", why);
        //and one a child could have written never runs
        Assert.Null(LinuxSandbox.Start(Project, Home, [], [], Fake(Project, "exit 0"), out why));
        Assert.Contains("is in a folder the sandbox can write", why, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void THE_NOTE_NAMES_WHAT_WAS_REFUSED()
    {
        Assert.Equal(SandboxRefusal.LinuxWriteLine("/p"), SandboxRefusal.LinuxNote("touch: cannot touch '/x': Read-only file system", "/p"));
        Assert.Equal(SandboxRefusal.LinuxWriteLine("/p"), SandboxRefusal.LinuxNote("npm error EROFS: read-only file system, open", "/p"));
        Assert.Equal(SandboxRefusal.SocketLine, SandboxRefusal.LinuxNote("Cannot connect to the Docker daemon at unix:///var/run/docker.sock.", "/p"));
        Assert.Null(SandboxRefusal.LinuxNote("cat: x: Permission denied", "/p"));
    }
}
