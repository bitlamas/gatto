using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Sandbox;

//the scratch mode of the sandbox, on folders the test makes and deletes whole, so no label outlives it
[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class SandboxScratchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-scratch-").FullName;
    private string Root => Path.Combine(_root, "outer", "task");
    private string Outer => Path.Combine(_root, "outer");
    private string Work => Path.Combine(Root, "work");
    private string Home => Path.Combine(_root, "home");
    private SandboxState? _state;

    private sealed class Ctx(string cwd, string home, SandboxState? sandbox, BackgroundTasks? tasks = null) : IToolContext
    {
        public string Cwd => cwd;
        public string HomePath => home;
        public IUserPrompter? Prompter => null;
        public SandboxState? Sandbox => sandbox;
        public BackgroundTasks? Tasks => tasks;
    }

    public void Dispose()
    {
        _state?.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    private SandboxState Scratch(Dictionary<string, string>? child = null)
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Home);
        var state = SandboxState.ForScratch(Root, child);
        _state = state;
        return state;
    }

    private Task<ToolResult> Run(SandboxState state, string command) =>
        new ShellTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { command }),
            new Ctx(Work, Home, state), CancellationToken.None);

    [WindowsFact]
    public async Task A_WRITE_IN_WORK_AND_TMP_SUCCEEDS_AND_OUTER_IS_REFUSED()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);

        var temp = await Run(state, "Write-Output $env:TEMP; Write-Output $env:TMP");
        Assert.False(temp.IsError, temp.Text);
        Assert.Equal([Path.Combine(Root, "tmp"), Path.Combine(Root, "tmp")],
            temp.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray());

        var inside = await Run(state, $"Set-Content -Path '{Path.Combine(Work, "in.txt")}' -Value x");
        Assert.False(inside.IsError, inside.Text);
        Assert.True(File.Exists(Path.Combine(Work, "in.txt")));

        var tmp = await Run(state, $"Set-Content -Path '{Path.Combine(Root, "tmp", "t.txt")}' -Value x");
        Assert.False(tmp.IsError, tmp.Text);
        Assert.True(File.Exists(Path.Combine(Root, "tmp", "t.txt")));

        var outside = await Run(state, $"Set-Content -Path '{Path.Combine(Outer, "out.txt")}' -Value x");
        Assert.True(outside.IsError, outside.Text);
        Assert.False(File.Exists(Path.Combine(Outer, "out.txt")));
    }

    [WindowsFact]
    public void A_GIT_FOLDER_OUTSIDE_THE_ROOT_LEAVES_PROJECT_AND_ROOTS_ALONE()
    {
        Directory.CreateDirectory(Path.Combine(Outer, ".git"));
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        Assert.Equal(Root, state.Project);
        Assert.Equal([Root], state.Roots);
        Assert.True(SandboxGrants.Holds(Root));
        Assert.DoesNotContain(";;;LW)", SandboxGrants.Label(Outer), StringComparison.Ordinal);
    }

    [WindowsFact]
    public void TEMP_IS_THE_ROOT_TMP_FOLDER()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        Assert.Equal(Path.Combine(Root, "tmp"), state.Temp);
        Assert.True(Directory.Exists(state.Temp));
    }

    [WindowsFact]
    public void A_PLANT_REFUSAL_LEAVES_THE_STATE_OFF_AND_SAYS_SO()
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Home);
        var state = SandboxState.ForScratchPlantedBy(Root, _ => throw new IOException("no"));
        _state = state;
        Assert.False(state.TurnOn("audition"));
        Assert.False(state.On);
        Assert.Contains(Root, state.DidNotStart ?? "", StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_root, SandboxGrants.FailedFile, SearchOption.AllDirectories));
    }

    [WindowsFact]
    public async Task A_BACKGROUND_PROCESS_THE_CHILD_STARTS_IS_GONE_AFTER_DISPOSE()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        var r = await Run(state, "(Start-Process powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep 120' -WindowStyle Hidden -PassThru).Id");
        Assert.False(r.IsError, r.Text);
        using var background = Process.GetProcessById(int.Parse(r.Text.Split('\n')[0].Trim()));
        Assert.False(background.HasExited);
        var jobs = state.Jobs;
        Assert.Contains(jobs, job => SandboxNative.IsProcessInJob(background.Handle, job, out var inJob) && inJob);
        Assert.DoesNotContain(jobs, job => SandboxNative.IsProcessInJob(SandboxNative.GetCurrentProcess(), job, out var inJob) && inJob);
        state.Dispose();
        _state = null;
        Assert.True(background.WaitForExit(Waits.Bound), "the background process outlived the closed job");
    }

    [WindowsFact]
    public async Task DISPOSE_LEAVES_THE_FOLDER_AND_TAKES_THE_LABELS()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        File.WriteAllText(Path.Combine(Work, "left.txt"), "x");
        state.Dispose();
        _state = null;
        Assert.True(Directory.Exists(Root));
        Assert.True(Directory.Exists(Path.Combine(Root, "tmp")));
        foreach (var path in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories).Prepend(Root))
            Assert.DoesNotContain(";;;LW)", SandboxGrants.Label(path), StringComparison.Ordinal);
    }

    [WindowsFact]
    public void HAS_RESIDUE_IS_FALSE_AND_REMOVE_RESIDUE_NULL_BEFORE_AND_AFTER()
    {
        var state = Scratch();
        Assert.False(state.HasResidue());
        Assert.Null(state.RemoveResidue());
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        Assert.False(state.HasResidue());
        Assert.Null(state.RemoveResidue());
    }

    [Fact]
    public void A_LATE_KEY_IS_NOT_IN_THE_COPY_AND_A_LOWER_CASE_KEY_IS_FOUND()
    {
        var child = new Dictionary<string, string> { ["GATTO_TEST_KEY"] = "v1" };
        var state = Scratch(child);
        child["GATTO_TEST_LATE"] = "v2";
        Assert.False(state.ChildEnvironment.ContainsKey("GATTO_TEST_LATE"));
        Assert.Equal("v1", state.ChildEnvironment["gatto_test_key"]);
    }

    [Fact]
    public void A_CHILD_KEY_IS_IN_THE_BLOCK_WITH_ITS_VALUE()
    {
        var child = new Dictionary<string, string> { ["GATTO_TEST_KEY"] = "v1" };
        var block = SandboxLaunch.EnvironmentBlock(new Dictionary<string, string?>(), "T", "C", child);
        Assert.Contains("GATTO_TEST_KEY=v1", block, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_SANDBOX_KEYS_WIN_OVER_CHILD()
    {
        var child = new Dictionary<string, string>
        {
            ["TEMP"] = @"C:\elsewhere",
            ["TMP"] = @"C:\elsewhere",
            ["UseSharedCompilation"] = "true",
            [SandboxLaunch.CommandVariable] = "not the command",
        };
        var block = SandboxLaunch.EnvironmentBlock(new Dictionary<string, string?>(), "T", "C", child);
        Assert.Contains("TEMP=T\0", block, StringComparison.Ordinal);
        Assert.Contains("TMP=T\0", block, StringComparison.Ordinal);
        Assert.Contains("UseSharedCompilation=false\0", block, StringComparison.Ordinal);
        Assert.Contains(SandboxLaunch.CommandVariable + "=" + SandboxLaunch.Wrapped("C") + "\0", block, StringComparison.Ordinal);
    }

    [Fact]
    public void A_KEY_IN_BOTH_HOLDS_THE_CHILD_VALUE()
    {
        var environment = new Dictionary<string, string?> { ["GATTO_TEST_SHARED"] = "env" };
        var child = new Dictionary<string, string> { ["GATTO_TEST_SHARED"] = "child" };
        var block = SandboxLaunch.EnvironmentBlock(environment, "T", "C", child);
        Assert.Contains("GATTO_TEST_SHARED=child\0", block, StringComparison.Ordinal);
    }

    [Fact]
    public void A_SESSION_BLOCK_IS_THE_LITERAL()
    {
        var environment = new Dictionary<string, string?> { ["B"] = "2", ["a"] = "1" };
        var expected = "a=1\0B=2\0DOTNET_CLI_USE_MSBUILD_SERVER=0\0GATTO_SANDBOX_COMMAND=" + SandboxLaunch.Wrapped("C") + "\0MSBUILDDISABLENODEREUSE=1\0TEMP=T\0TMP=T\0UseSharedCompilation=false\0\0";
        var block = SandboxLaunch.EnvironmentBlock(environment, "T", "C");
        Assert.Equal(expected, block);
        Assert.Equal(expected, SandboxLaunch.EnvironmentBlock(environment, "T", "C", new Dictionary<string, string>()));
    }

    [Fact]
    public void A_SCRATCH_BLOCK_HOLDS_NO_GATTO_KEY_IT_WAS_NOT_GIVEN()
    {
        var environment = new Dictionary<string, string?> { ["GATTO_HOME"] = @"C:\elsewhere", ["gatto_test_lower"] = "1", ["MY_GATTO_X"] = "kept" };
        var child = new Dictionary<string, string> { ["GATTO_TEST_KEY"] = "v1" };
        string[] Names(bool scratch) => [.. SandboxLaunch.EnvironmentBlock(environment, "T", "C", child, scratch).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e[..e.IndexOf('=')]).Where(n => n.Contains("gatto", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)];
        Assert.Equal([SandboxLaunch.CommandVariable, "GATTO_TEST_KEY", "MY_GATTO_X"], Names(scratch: true));
        Assert.Equal(["GATTO_HOME", SandboxLaunch.CommandVariable, "GATTO_TEST_KEY", "gatto_test_lower", "MY_GATTO_X"], Names(scratch: false));
    }

    [WindowsFact]
    public async Task A_SCRATCH_CHILD_DOES_NOT_READ_WHERE_GATTOS_HOME_IS()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        const string command = "Write-Output \"home=[$env:GATTO_HOME] kept=[$env:TEST_KEPT]\"";
        var startInfo = ShellTool.StartInfo(command, Work, null);
        startInfo.Environment["GATTO_HOME"] = @"C:\elsewhere";
        startInfo.Environment["TEST_KEPT"] = "yes";
        using var launch = SandboxLaunch.Start(state, startInfo, PowerShellUtf8.WithPrelude(command, sandbox: true));
        var outText = await launch.Stdout.ReadToEndAsync().WaitAsync(Waits.Bound);
        launch.Process.WaitForExit(Waits.Bound);
        Assert.Contains("home=[] kept=[yes]", outText, StringComparison.Ordinal);
    }

    //what a run drew is in gatto's memory while the model acts, and listing a process's modules takes the right to read its memory
    [WindowsFact]
    public async Task A_SCRATCH_CHILD_CANNOT_OPEN_GATTOS_MEMORY()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        string Ask(string process) => $"$n = 0; try {{ $n = [Diagnostics.Process]::GetProcessById({process}).Modules.Count }} catch {{ }}; if ($n -gt 0) {{ 'open' }} else {{ 'refused' }}";
        var gatto = Ask(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("open", (await Run(state, Ask("$PID"))).Text.Trim());
        Assert.Equal("refused", (await Run(state, gatto)).Text.Trim());
        var unheld = await new ShellTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { command = gatto }), new Ctx(Work, Home, null), CancellationToken.None);
        Assert.Equal("open", unheld.Text.Trim());
    }

    [WindowsFact]
    public async Task A_CHILD_KEY_REACHES_THE_CHILD_AND_A_POWERSHELL_IT_STARTS()
    {
        var state = Scratch(new Dictionary<string, string> { ["GATTO_TEST_KEY"] = "v1" });
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        var r = await Run(state, "Write-Output $env:GATTO_TEST_KEY; powershell -NoProfile -Command 'Write-Output $env:GATTO_TEST_KEY'");
        Assert.False(r.IsError, r.Text);
        var lines = r.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        Assert.Equal(["v1", "v1"], lines);
    }

    [WindowsFact]
    public async Task A_BYPASS_IN_CHILD_ENVIRONMENT_RUNS_A_SCRIPT_FILE()
    {
        var state = Scratch(new Dictionary<string, string> { ["PSExecutionPolicyPreference"] = "Bypass" });
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        var script = Path.Combine(Work, "say.ps1");
        File.WriteAllText(script, "Write-Output 'scratch line'");
        var command = $"& '{script}'";
        var startInfo = ShellTool.StartInfo(command, Work, null);
        startInfo.Environment["PSExecutionPolicyPreference"] = "Restricted";
        var launch = SandboxLaunch.Start(state, startInfo, PowerShellUtf8.WithPrelude(command, sandbox: true));
        var outText = await launch.Stdout.ReadToEndAsync().WaitAsync(Waits.Bound);
        await launch.Stderr.ReadToEndAsync().WaitAsync(Waits.Bound);
        launch.Process.WaitForExit(Waits.Bound);
        launch.Dispose();
        Assert.Contains("scratch line", outText, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task A_STATE_WITHOUT_CHILD_ENVIRONMENT_REFUSES_THE_SCRIPT()
    {
        var state = Scratch();
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        var script = Path.Combine(Work, "say.ps1");
        File.WriteAllText(script, "Write-Output 'scratch line'");
        var command = $"& '{script}'";
        var startInfo = ShellTool.StartInfo(command, Work, null);
        startInfo.Environment["PSExecutionPolicyPreference"] = "Restricted";
        var launch = SandboxLaunch.Start(state, startInfo, PowerShellUtf8.WithPrelude(command, sandbox: true));
        var outText = await launch.Stdout.ReadToEndAsync().WaitAsync(Waits.Bound);
        var errText = await launch.Stderr.ReadToEndAsync().WaitAsync(Waits.Bound);
        launch.Process.WaitForExit(Waits.Bound);
        launch.Dispose();
        Assert.DoesNotContain("scratch line", outText, StringComparison.Ordinal);
        Assert.True(errText.Contains("about_Execution_Policies", StringComparison.Ordinal)
            || errText.Contains("PSSecurityException", StringComparison.Ordinal), errText);
    }
}