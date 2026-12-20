using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class CheckShellTests : IDisposable
{
    private readonly ScratchTask _task = new();

    public void Dispose() => _task.Dispose();

    [WindowsFact]
    public async Task A_SCRIPT_GIVES_ITS_OUTPUT_ITS_EXIT_AND_THE_POWERSHELL_THAT_RAN()
    {
        _task.Write("say.ps1", "param([string]$Path)\nWrite-Output (Get-Content $Path)\nWrite-Output $env:TEMP");
        _task.Write("it's here.txt", "one line");
        var run = await _task.Shell().ScriptAsync("say.ps1", "it's here.txt", CancellationToken.None);
        Assert.Equal((0, false, ""), (run.ExitCode, run.TimedOut, run.Stderr));
        Assert.Equal(["one line", Path.Combine(_task.Root, "tmp")], run.Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(ShellTool.ExeName, run.Shell);
        Assert.Contains(run.Shell, new[] { "pwsh.exe", "powershell.exe" });
        Assert.False(run.Failed);
    }

    [WindowsFact]
    public async Task A_SCRIPT_THAT_FAILS_SAYS_THE_SHELLS_OWN_LINE()
    {
        _task.Write("bad.ps1", "Write-Output 'before'\nthrow 'nothing to read'");
        _task.Write("in.txt", "");
        var run = await _task.Shell().ScriptAsync("bad.ps1", "in.txt", CancellationToken.None);
        Assert.NotEqual(0, run.ExitCode);
        Assert.True(run.Failed);
        Assert.Contains("before", run.Stdout, StringComparison.Ordinal);
        Assert.StartsWith(run.Shell + ": ", run.FailedLine, StringComparison.Ordinal);
        Assert.Contains(run.FailedLine[(run.Shell.Length + 2)..], run.Stderr, StringComparison.Ordinal);
        Assert.True(run.FailedLine.Length > run.Shell.Length + 2);
    }

    [WindowsFact]
    public async Task A_SCRIPT_THE_SHELL_CANNOT_PARSE_SAYS_WHY_AND_NOT_WHERE()
    {
        _task.Write("bad.ps1", "Write-Output 'before'\nif ($a {\n  1\n}\n");
        var run = await _task.Shell().ScriptAsync("bad.ps1", null, CancellationToken.None);
        Assert.True(run.Failed);
        Assert.Equal("", run.Stdout.Trim());
        Assert.DoesNotMatch(@":\d+ \S+:\d+", run.FailedLine);
        Assert.Contains(run.FailedLine[(run.Shell.Length + 2)..], run.Stderr, StringComparison.Ordinal);
    }

    //the sentence whole, on one line, with no colour and no path of this machine, whichever PowerShell said it
    [WindowsFact]
    public async Task AN_ERROR_IS_ONE_PLAIN_LINE_THAT_NAMES_NO_FOLDER_OF_THE_USER()
    {
        const string words = "a message of more letters than the hundred and twenty a window is wide, which Windows PowerShell would break in the middle of";
        _task.Write("a.ps1", $"throw '{words}'");
        _task.Write("b.ps1", "Get-Content never-there.txt -ErrorAction Stop");
        var (thrown, missing) = (await _task.Shell().ScriptAsync("a.ps1", null, CancellationToken.None), await _task.Shell().ScriptAsync("b.ps1", null, CancellationToken.None));
        Assert.EndsWith(words, thrown.FailedLine, StringComparison.Ordinal);
        Assert.Contains(@"'.\never-there.txt'", missing.FailedLine, StringComparison.Ordinal);
        foreach (var run in new[] { thrown, missing })
        {
            Assert.DoesNotContain(_task.Work, run.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain('\u001b', run.Stderr);
            Assert.DoesNotContain("char:", run.FailedLine, StringComparison.Ordinal);
        }
    }

    [WindowsTheory]
    [InlineData("At .\\a.ps1:1 char:8\r\n+ if ($a {\r\n+        ~\r\nUnexpected token.\r\nAt .\\a.ps1:1 char:9\r\n+ x\r\nAnother.", "Unexpected token.")]
    [InlineData("At .\\a.ps1:1 char:8\r\n+ if ($a {\r\n+        ~\r\nUnexpected token \r\n'{' here.\r\n    + CategoryInfo : ParserError", "Unexpected token '{' here.")]
    [InlineData("In .\\a.ps1:1 Zeichen:8\r\n+ if ($a {\r\nUnerwartetes Token.", "Unerwartetes Token.")]
    [InlineData("At .\\a.ps1:1 char:8\r\n+ if ($a {", "At .\\a.ps1:1 char:8")]
    [InlineData("Get-Item : Cannot find path \r\n'.\\x' because it \r\ndoes not exist.\r\nAt line:2 char:1\r\n+ Get-Item x\r\n+ ~~~\r\n", "Get-Item : Cannot find path '.\\x' because it does not exist.")]
    [InlineData("Get-Item : Introuvable\r\nAu niveau de la ligne:2 : 1\r\n+ Get-Item x\r\n", "Get-Item : Introuvable")]
    [InlineData("nothing to read\r\nnothing at all\r\n", "nothing to read")]
    [InlineData("\r\n \r\n", "failed and said nothing")]
    [InlineData("", "failed and said nothing")]
    public void THE_FAILED_LINE_IS_THE_SHELLS_REASON(string stderr, string line) =>
        Assert.Equal("powershell.exe: " + line, new ShellRun(1, "", stderr, "powershell.exe", false).FailedLine);

    [WindowsFact]
    public void A_RUN_FAILED_BY_ITS_EXIT_ITS_ERRORS_OR_ITS_TIME()
    {
        var clean = new ShellRun(0, "out", " \r\n", "powershell.exe", false);
        Assert.False(clean.Failed);
        Assert.True((clean with { ExitCode = 1 }).Failed);
        Assert.True((clean with { TimedOut = true }).Failed);
        Assert.True((clean with { Stderr = "\r\n  the line \r\nmore" }).Failed);
        Assert.Equal("powershell.exe: the line", (clean with { Stderr = "\r\n  the line \r\nmore" }).FailedLine);
    }

    [WindowsFact]
    public async Task A_SCRIPT_PAST_THE_BOUND_IS_KILLED_AND_THE_NEXT_ONE_RUNS()
    {
        _task.Write("slow.ps1", "Write-Output 'before'\nSet-Content started.txt $PID\nStart-Sleep 300\nWrite-Output 'after'");
        _task.Write("in.txt", "");
        var clock = new HandClock();
        var shell = _task.Shell(TimeSpan.FromSeconds(50), clock);
        var running = shell.ScriptAsync("slow.ps1", "in.txt", CancellationToken.None);
        var pid = 0;
        Waits.Until(() => ReadPid(out pid), () => "the script never started");
        using var child = Process.GetProcessById(pid);
        clock.Advance(TimeSpan.FromSeconds(49));
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var run = await running.WaitAsync(Waits.Bound);
        Assert.True(run.TimedOut);
        Assert.True(run.Failed);
        Assert.Contains("before", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("after", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("gatto stopped it", run.FailedLine, StringComparison.Ordinal);
        Assert.True(child.WaitForExit(Waits.Bound), "the script outlived its kill");

        var next = await _task.Shell().RunAsync("Write-Output 'next'", CancellationToken.None);
        Assert.Equal((0, "next"), (next.ExitCode, next.Stdout.Trim()));

        bool ReadPid(out int id)
        {
            id = 0;
            try { return int.TryParse(File.ReadAllText(Path.Combine(_task.Work, "started.txt")).Trim(), out id); }
            catch (IOException) { return false; }
        }
    }

    [WindowsFact]
    public async Task A_STOPPED_CHECK_KILLS_ITS_SCRIPT_AND_THROWS()
    {
        using var stop = new CancellationTokenSource();
        var running = _task.Shell().RunAsync("Set-Content started.txt x; Start-Sleep 300", stop.Token);
        Waits.Until(() => File.Exists(Path.Combine(_task.Work, "started.txt")), () => "the command never started");
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Waits.Bound));
        Assert.All(_task.State.Jobs, job => Assert.Equal(0, Active(job)));
    }

    private static int Active(SandboxNative.JobHandle job)
    {
        var active = -1;
        Waits.Until(() =>
        {
            Assert.True(SandboxNative.QueryInformationJobObject(job, SandboxNative.JobObjectBasicAccountingInformation, out var info,
                System.Runtime.InteropServices.Marshal.SizeOf<SandboxNative.JobBasicAccounting>(), IntPtr.Zero));
            return (active = (int)info.ActiveProcesses) == 0;
        }, () => $"{active} processes are still in the job");
        return active;
    }

    [WindowsFact]
    public async Task A_PROCESS_LEFT_HOLDING_THE_PIPE_DOES_NOT_HOLD_THE_CHECK()
    {
        var run = await _task.Shell().RunAsync(
            "Write-Output 'kept'; $p = New-Object Diagnostics.ProcessStartInfo 'powershell.exe','-NoProfile -Command Start-Sleep 300'; $p.UseShellExecute = $false; [void][Diagnostics.Process]::Start($p)",
            CancellationToken.None).WaitAsync(Waits.Bound);
        Assert.Equal((0, "kept", false), (run.ExitCode, run.Stdout.Trim(), run.TimedOut));
    }

    [WindowsFact]
    public async Task A_SANDBOX_THAT_IS_NOT_ON_RUNS_NOTHING()
    {
        using var off = new ScratchTask(on: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.Shell().RunAsync("Set-Content ran.txt x", CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(off.Work, "ran.txt")));
    }

    //the NuGet cache and the grants are no part of a scratch folder, so naming them would tell the model a write could go there
    [WindowsFact]
    public async Task A_REFUSED_WRITE_IN_A_SCRATCH_FOLDER_NAMES_THAT_FOLDER_ALONE()
    {
        var args = JsonSerializer.SerializeToElement(new { command = $"Set-Content -Path '{Path.Combine(_task.Outer, "out.txt")}' -Value x" });
        var result = await new ShellTool().ExecuteAsync(args, _task, CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains($"sandbox: writes outside {_task.Root} are refused.", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox_grants", result.Text, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task A_BACKGROUND_COMMAND_GETS_THE_SAME_LINE()
    {
        using var tasks = new BackgroundTasks();
        var ended = new TaskCompletionSource<BackgroundEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        tasks.Ended = e => ended.TrySetResult(e);
        _task.Tasks = tasks;
        var args = JsonSerializer.SerializeToElement(new { command = $"Set-Content -Path '{Path.Combine(_task.Outer, "out.txt")}' -Value x", background = true });
        await new ShellTool().ExecuteAsync(args, _task, CancellationToken.None);
        var end = await ended.Task.WaitAsync(Waits.Bound);
        Assert.Contains($"sandbox: writes outside {_task.Root} are refused.", end.Text, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_SESSIONS_REFUSAL_LINE_IS_WHAT_IT_WAS()
    {
        const string refused = "Set-Content : denied UnauthorizedAccessException";
        Assert.EndsWith("sandbox: writes outside P, the NuGet cache and sandbox_grants are refused.", ShellTool.Compose("", refused, 0, false, "P", ["P"]), StringComparison.Ordinal);
        Assert.EndsWith("sandbox: writes outside P are refused.", ShellTool.Compose("", refused, 0, false, "P", ["P"], scratch: true), StringComparison.Ordinal);
    }
}
