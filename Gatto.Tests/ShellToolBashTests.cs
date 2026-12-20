using System.Diagnostics;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Tools;

namespace Gatto.Tests;

//the bash twin of ShellToolTests, each running the real shell
public sealed class ShellToolBashTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-bash-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private async Task<ToolResult> Run(string command, int? timeout_ms = null, bool background = false) =>
        await new ShellTool().ExecuteAsync(timeout_ms is { } t ? JsonSerializer.SerializeToElement(new { command, timeout_ms = t, background })
            : JsonSerializer.SerializeToElement(new { command, background }), new TestToolContext(_dir), default);

    [LinuxFact]
    public async Task IT_IS_BASH_IN_THE_FOLDER_AND_THE_OUTPUT_IS_THE_COMPOSERS_TEXT()
    {
        Assert.StartsWith("Run a bash command in the working directory;", new ShellTool().Description, StringComparison.Ordinal);
        Assert.Equal(_dir, (await Run("[[ -n $BASH_VERSION ]] && pwd")).Text);
        var r = await Run("echo 'out line'; echo 'err line' >&2; exit 2");
        Assert.Equal("out line\n" + ShellTool.StderrMarker + "\nerr line\n(exit code 2)", r.Text);
        Assert.True(r.IsError);
        Assert.Equal("exit 2", r.Gloss);
    }

    [LinuxFact]
    public async Task UTF8_ARRIVES_WHOLE_BOTH_WAYS_AND_A_READ_OF_STDIN_ENDS_AT_ONCE()
    {
        Assert.Equal("terra 月球 café", (await Run("cat; echo 'terra 月球 café'")).Text);
        Assert.Equal("61c3a9e697a5", (await Run("printf 'aé日' | od -An -tx1 | tr -d ' \\n'")).Text);
    }

    //a password asked for on gatto's terminal would go unseen and the typed keys would become a message, so there is no terminal to ask on
    [LinuxFact]
    public async Task A_COMMAND_HAS_A_SESSION_OF_ITS_OWN_AND_NO_TERMINAL()
    {
        Assert.Equal("own", (await Run("read -r -a s < /proc/$$/stat; [ \"${s[5]}\" = $$ ] && echo own || echo \"${s[5]} is not $$\"")).Text);
        var r = await Run("read -r x < /dev/tty");
        Assert.True(r.IsError);
        Assert.Contains("/dev/tty", r.Text, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task WHAT_STILL_RUNS_ENDS_WHEN_GATTO_DOES()
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/bash", ["-c", "sleep 60; true"]) { UseShellExecute = false })!;
        ShellChildren.Add(child);
        ShellChildren.End(child.Id);
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await child.WaitForExitAsync(bound.Token);
        Assert.NotEqual(0, child.ExitCode);
    }

    private string[] Written(string file) => File.ReadAllLines(Path.Combine(_dir, file));
    private static bool Runs(string pid) => OwnSession.Members().Any(m => m.Pid == int.Parse(pid));

    //the shell of such a job has ended, so no parent link leads to it. timeout puts its own child in another process group
    [LinuxFact]
    public async Task A_JOB_LEFT_BY_A_FINISHED_COMMAND_ENDS_WITH_GATTO_UNLESS_IT_RUNS_UNDER_NOHUP()
    {
        await Run("echo $$ > pids; sleep 60 >/dev/null 2>&1 & echo $! >> pids; timeout 60 sleep 59 >/dev/null 2>&1 & echo $! >> pids; nohup sleep 60 >/dev/null 2>&1 & echo $! >> pids; sleep 0.3");
        var pids = Written("pids");
        try
        {
            Assert.Equal([false, true, true, true], pids.Select(Runs));
            await Run("true");   //a later command must not make gatto forget the earlier one's jobs
            ShellChildren.End(int.Parse(pids[0]));
            Assert.Equal([false, false, false, true], pids.Select(Runs));
        }
        finally { OwnSession.End(int.Parse(pids[0])); }
        Assert.False(Runs(pids[3]));
    }

    [LinuxFact]
    public async Task A_TIMEOUT_ENDS_A_JOB_WHOSE_PARENT_HAS_ALREADY_ENDED()
    {
        await Run("(sleep 60 & echo $! > pid); sleep 30", 800);
        Assert.False(Runs(Assert.Single(Written("pid"))));
    }

    private sealed class TaskContext(string cwd, BackgroundTasks tasks) : IToolContext
    {
        public string Cwd => cwd;
        public string HomePath => cwd;
        public IUserPrompter? Prompter => null;
        public BackgroundTasks? Tasks => tasks;
    }

    [LinuxFact]
    public async Task A_KILLED_BACKGROUND_TASK_TAKES_ITS_ORPHANS_WITH_IT()
    {
        using var tasks = new BackgroundTasks();
        await new ShellTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { command = "(sleep 60 & echo $! > part; mv part pid); sleep 30", background = true }),
            new TaskContext(_dir, tasks), default);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(_dir, "pid")), TimeSpan.FromSeconds(10)));
        Assert.True(tasks.Kill(1, BackgroundTasks.ByTasks));
        Assert.False(Runs(Assert.Single(Written("pid"))));
    }

    //the user's startup files and BASH_ENV would make a command mean something else on this machine
    [LinuxFact]
    public void NO_STARTUP_FILE_RUNS()
    {
        var psi = ShellTool.StartInfo("x", _dir);
        Assert.Equal(["--noprofile", "--norc", "-c", "x"], psi.ArgumentList);
        Assert.False(psi.Environment.ContainsKey("BASH_ENV"));
        Assert.True(psi.RedirectStandardInput);
    }

    [LinuxFact]
    public async Task A_TIMED_OUT_COMMAND_KEEPS_WHAT_IT_PRINTED_AND_ONE_THAT_PRINTED_NOTHING_SAYS_SO()
    {
        var r = await Run("echo before; sleep 30", 800);
        Assert.True(r.IsError);
        Assert.Equal(ShellTool.TimedOutGloss, r.Gloss);
        Assert.Equal("command timed out after 800ms, killed; output so far:\nbefore", r.Text);
        Assert.Equal("command timed out after 500ms, killed; no output", (await Run("sleep 30", 500)).Text);
    }

    [LinuxFact]
    public async Task A_TIMEOUT_LEAVES_NEITHER_THE_SHELL_NOR_ITS_CHILDREN_RUNNING()
    {
        await Run("echo $$ > pids; (echo $BASHPID >> pids; sleep 30; true) & sleep 30; true", 1000);
        var pids = File.ReadAllLines(Path.Combine(_dir, "pids"));
        Assert.Equal(2, pids.Length);
        foreach (var pid in pids)
        {
            try { using var p = Process.GetProcessById(int.Parse(pid)); Assert.True(p.WaitForExit(5_000), $"{pid} is still running"); }
            catch (ArgumentException) { } //gone, as it should be
        }
    }

    [LinuxFact]
    public async Task A_BACKGROUND_CHILD_HOLDING_THE_PIPE_DOES_NOT_HANG_THE_TOOL()
    {
        var run = Run("sleep 25 & echo $! > pid; echo launched", 60_000);
        Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))) == run, "the tool waited on the background child");
        var r = await run;
        Assert.False(r.IsError);
        Assert.Contains("launched", r.Text, StringComparison.Ordinal);
        Assert.Contains(ShellTool.PipeHeldNote, r.Text, StringComparison.Ordinal);
        using var left = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(_dir, "pid"))));
        left.Kill();
    }

    [LinuxFact]
    public async Task A_BACKGROUND_FALSE_CALL_READS_AS_TODAY_AND_A_TRUE_ONE_WITH_NO_REGISTRY_SAYS_SO_FIRST()
    {
        Assert.Equal("here", (await Run("echo here")).Text);
        Assert.Equal(ShellTool.ForegroundNote + "\nhere", (await Run("echo here", background: true)).Text);
    }

    //two gattos must read one number for one process, or a live one reads as gone
    [LinuxFact]
    public void ONE_PROCESS_HAS_ONE_START_AND_A_GONE_ONE_HAS_NONE()
    {
        var seen = new HashSet<long?>();
        for (var i = 0; i < 5; i++) { seen.Add(Gatto.Core.ProcessStart.Ticks(Environment.ProcessId)); Thread.Sleep(15); }
        Assert.NotNull(Assert.Single(seen));
        Assert.Null(Gatto.Core.ProcessStart.Ticks(int.MaxValue));
    }
}
