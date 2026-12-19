using System.Text.Json;
using Gatto.Core.Tools;

namespace Gatto.Tests;

public class ShellToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-test-").FullName;
    private IToolContext Ctx => new TestToolContext(_dir);
    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);
    //teardown must never fail a passing test, so a delete that races the killed child's handle retries and then gives up quietly
    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try { Directory.Delete(_dir, recursive: true); return; }
            catch (IOException) { Thread.Sleep(25); }
            catch (UnauthorizedAccessException) { Thread.Sleep(25); }
        }
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { } //give up quietly, an untidy temp directory is not worth failing a test over
    }

    [WindowsFact]
    public async Task Runs_command_in_cwd_and_captures_stdout()
    {
        var r = await new ShellTool().ExecuteAsync(Args(new { command = "Get-Location | Select-Object -ExpandProperty Path" }), Ctx, default);
        Assert.False(r.IsError);
        Assert.Contains(Path.GetFileName(_dir), r.Text);
    }

    [Fact]
    public async Task Nonzero_exit_is_error_with_code()
    {
        var r = await new ShellTool().ExecuteAsync(Args(new { command = "exit 3" }), Ctx, default);
        Assert.True(r.IsError);
        Assert.Contains("exit code 3", r.Text);
    }

    [WindowsFact]
    public async Task Stderr_is_captured()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "[Console]::Error.WriteLine('boom'); exit 0" }), Ctx, default);
        Assert.Contains("boom", r.Text);
    }

    [WindowsFact]
    public async Task Timeout_kills_and_reports()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Start-Sleep -Seconds 30", timeout_ms = 1500 }), Ctx, default);
        Assert.True(r.IsError);
        Assert.Contains("timed out", r.Text);
    }

    //the output printed before the timeout comes back under the note, and the kill's exit code is gatto's, so no exit line is written
    [WindowsFact]
    public async Task A_TIMED_OUT_COMMAND_KEEPS_WHAT_IT_PRINTED()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Write-Output 'before the wait'; Start-Sleep -Seconds 30", timeout_ms = 4000 }), Ctx, default);

        Assert.True(r.IsError);
        Assert.Equal("timed out", r.Gloss);
        Assert.Equal("command timed out after 4000ms, killed; output so far:\nbefore the wait", r.Text.Replace("\r\n", "\n"));
    }

    [WindowsFact]
    public async Task A_TIMED_OUT_COMMAND_THAT_PRINTED_NOTHING_SAYS_SO()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Start-Sleep -Seconds 30", timeout_ms = 1500 }), Ctx, default);

        Assert.Equal("command timed out after 1500ms, killed; no output", r.Text);
    }

    [Fact]
    public void A_TIMED_OUT_COMPOSE_WRITES_NO_EXIT_LINE() =>
        Assert.Equal("partial", ShellTool.Compose("partial\r\n", "", -1, pipeHeld: false, null, null, timedOut: true));

    [Fact]
    public async Task Shell_GlossIsExitCode()
    {
        var r = await new ShellTool().ExecuteAsync(Args(new { command = "exit 0" }), Ctx, default);
        Assert.Equal("exit 0", r.Gloss);
    }

    //the start info redirects stdin, so the tool can close it (ChildStdinTests drives the read)
    [Fact]
    public void The_start_info_redirects_stdin()
    {
        var psi = ShellTool.StartInfo("exit 0", _dir);
        Assert.True(psi.CreateNoWindow);   //a known match, so the assertion proves these are the tool's own settings
        Assert.True(psi.RedirectStandardInput);
    }

    //the tool must leave no child of its own running when it returns, so the timeout path is the one this test drives
    [WindowsFact]
    public async Task The_tools_own_child_has_exited_when_the_tool_returns()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Set-Content -Path pid.txt -Value $PID; Start-Sleep -Seconds 30", timeout_ms = 5000 }), Ctx, default);
        var returned = DateTime.Now;

        Assert.Contains("timed out", r.Text);
        var pid = int.Parse(File.ReadAllText(Path.Combine(_dir, "pid.txt")).Trim());
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            //the 5 s wait is well below the 30 s sleep, and a pid that started after the return is a reused one
            Assert.True(p.WaitForExit(5_000) || p.StartTime > returned, $"the tool's child {pid} is still running");
        }
        catch (ArgumentException) { } //the process is gone, which is the property this test wants
    }

    [WindowsFact]
    public async Task Backgrounded_child_holding_the_pipe_does_not_hang_the_tool()
    {
        //a grandchild holding the stdout handle means EOF never comes, so the 20 s bound is what tells a hang from a bounded drain
        var run = new ShellTool().ExecuteAsync(Args(new
        {
            //the sleeper must not inherit the test's temp cwd, or it holds that directory open past Dispose
            command = "Start-Process -NoNewWindow -FilePath powershell -WorkingDirectory $env:TEMP -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30'; Write-Output 'launched'",
            timeout_ms = 60_000,   //the child exits cleanly, so the shell timeout must not be what saves the test
        }), Ctx, default);

        var winner = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(winner == run, "shell tool did not return while a background child held the stdout pipe");
        var r = await run;
        Assert.False(r.IsError);
        Assert.Contains("launched", r.Text);          //output written before the exit still comes back
        Assert.Contains("background child", r.Text);  //a held pipe is disclosed in the text
    }

    [WindowsFact]
    public async Task Captures_non_ascii_output_without_corruption()
    {
        //PS 5.1 writes redirected stdout through the OEM codepage, so CJK comes back as ? unless the prelude forces UTF-8
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Write-Output 'terra 月球 café'" }), Ctx, default);
        Assert.False(r.IsError);
        //the exact equality also fails on a leading UTF-8 BOM, which would corrupt a path the model reuses
        Assert.Equal("terra 月球 café", r.Text);
    }

    [WindowsFact]
    public async Task Leading_using_statement_still_runs_with_utf8()
    {
        //a using statement has to be first in a PowerShell script, so the UTF-8 prelude goes after it
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "using namespace System.Text; Write-Output '月球 café'" }), Ctx, default);
        Assert.False(r.IsError);
        Assert.Equal("月球 café", r.Text);
    }

    [WindowsFact]
    public async Task Leading_param_block_still_runs_with_utf8()
    {
        //a leading param() block is the other shape the prelude must follow, and the default value still applies
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "param([int]$n=2) Write-Output \"$n 月球\"" }), Ctx, default);
        Assert.False(r.IsError);
        Assert.Equal("2 月球", r.Text);
    }

    //a nested powershell prints the bytes it reads from its stdin, so the test reads what a native program receives
    [WindowsFact]
    public async Task A_string_piped_to_a_native_program_arrives_as_utf8_without_a_bom()
    {
        const string dump = "$ms = New-Object IO.MemoryStream; [Console]::OpenStandardInput().CopyTo($ms); [BitConverter]::ToString($ms.ToArray())";
        var command = "('a' + [char]0xE9 + [char]0x65E5) | powershell -NoProfile -NonInteractive -Command '" + dump + "'";
        var r = await new ShellTool().ExecuteAsync(Args(new { command }), Ctx, default);
        Assert.False(r.IsError, r.Text);
        Assert.StartsWith("61-C3-A9-E6-97-A5", r.Text.Trim(), StringComparison.Ordinal);
        Assert.DoesNotContain("EF-BB-BF", r.Text, StringComparison.Ordinal);
    }

    //the prelude sits on its own line, so the error quotes the command alone and its position reads one line down
    [WindowsFact]
    public async Task A_failed_command_error_quotes_the_command_line_without_the_prelude()
    {
        var r = await new ShellTool().ExecuteAsync(Args(new { command = "Get-Item .\\nope" }), Ctx, default);
        Assert.True(r.IsError, r.Text);
        Assert.Contains("At line:2 char:1", r.Text, StringComparison.Ordinal);
        Assert.Contains("+ Get-Item .\\nope", r.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("$__e", r.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("OutputEncoding", r.Text, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task THE_FOREGROUND_RESULT_IS_THE_COMPOSER_S_TEXT()
    {
        var r = await new ShellTool().ExecuteAsync(
            Args(new { command = "Write-Output 'out line'; [Console]::Error.WriteLine('err line'); exit 2" }), Ctx, default);

        Assert.Equal(ShellTool.Compose("out line\r\n", "err line\r\n", 2, pipeHeld: false, null, null), r.Text);
        Assert.Equal("out line\n" + ShellTool.StderrMarker + "\nerr line\n(exit code 2)", r.Text.Replace("\r\n", "\n"));
    }

    [WindowsFact]
    public void THE_SCHEMA_OFFERS_THE_BACKGROUND_FLAG_AND_THE_DESCRIPTION_SAYS_WHERE_THE_DEFAULT_APPLIES()
    {
        var tool = new ShellTool();
        Assert.Equal("boolean", tool.ParametersSchema.GetProperty("properties").GetProperty("background").GetProperty("type").GetString());
        Assert.Equal(["command"], tool.ParametersSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("Run a PowerShell command in the working directory; timeout_ms defaults to 120000 in the foreground, "
            + "background true returns at once and the output arrives when the command ends, so a long command goes in the background.",
            tool.Description);
    }

    [Fact]
    public async Task A_BACKGROUND_CALL_WITH_NO_REGISTRY_RUNS_IN_THE_FOREGROUND_AND_SAYS_SO_FIRST()
    {
        var plain = await new ShellTool().ExecuteAsync(Args(new { command = "Write-Output 'here'; exit 1" }), Ctx, default);
        var flagged = await new ShellTool().ExecuteAsync(Args(new { command = "Write-Output 'here'; exit 1", background = true }), Ctx, default);

        Assert.Null(Ctx.Tasks);
        Assert.Equal(ShellTool.ForegroundNote + "\n" + plain.Text, flagged.Text);
        Assert.Equal(plain.IsError, flagged.IsError);
        Assert.Equal(plain.Gloss, flagged.Gloss);
    }

    [WindowsFact]
    public async Task A_BACKGROUND_FALSE_CALL_READS_AS_TODAY()
    {
        var r = await new ShellTool().ExecuteAsync(Args(new { command = "Write-Output 'here'", background = false }), Ctx, default);
        Assert.Equal("here", r.Text);
    }

    [WindowsFact]
    public void THE_SHELL_PRELUDE_SETS_THE_INPUT_ENCODING()
    {
        var tool = ShellTool.StartInfo("x", Path.GetTempPath()).ArgumentList[^1];
        //the assignment, not the bare words (a comment keeps those). only a real console shows it took effect
        Assert.Contains("[Console]::InputEncoding = $__e;", tool, StringComparison.Ordinal);
    }
}
