using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;

namespace Gatto.Roles.Audition.Work;

//what one command of a check gave. the exit code is 0 or not 0, the sandbox's wrapper turns a script's own number into 1
internal sealed partial record ShellRun(int ExitCode, string Stdout, string Stderr, string Shell, bool TimedOut)
{
    //the shell said something went wrong, which is another finding than a wrong answer
    public bool Failed => TimedOut || ExitCode != 0 || Stderr.Trim().Length > 0;

    //the PowerShell and its own words
    public string FailedLine => $"{Shell}: {(TimedOut ? "still running when gatto stopped it" : FirstError ?? "failed and said nothing")}";

    //the first error on one line: its words, which end where the place or a line that opens with + begins. a script that can't be parsed has the place first
    private string? FirstError
    {
        get
        {
            string[] lines = [.. Stderr.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];
            var first = lines.Length > 0 && Place().IsMatch(lines[0]) ? Math.Max(0, Array.FindIndex(lines, 1, l => l[0] != '+')) : 0;
            var last = Array.FindIndex(lines, Math.Min(first + 1, lines.Length), l => l[0] == '+' || Place().IsMatch(l));
            //with no place after them the words are the script's own, and one line is enough of those
            return lines.Length == 0 ? null : WorkFiles.Short(string.Join(' ', lines[first..(last < 0 ? first + 1 : last)]), 300);
        }
    }

    //a line and a character at the end, with the words for them in the language of the machine
    [GeneratedRegex(@":\d+ (\S+:|: )\d+$")]
    private static partial Regex Place();
}

//runs a script for a check, under the task's own sandbox and in the PowerShell the model's calls ran in
[SupportedOSPlatform("windows")]
internal sealed class CheckShell(SandboxState state, string work, TimeSpan? bound = null, TimeProvider? clock = null)
{
    //what the shell tool gives a command that names no timeout
    public static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(120_000);

    //in this view both shells say an error the same way, where 7 would colour it and put the words last
    private const string PlainErrors = "$ErrorView = 'NormalView'; if ($PSStyle) { $PSStyle.OutputRendering = 'PlainText' }\n";

    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(ShellTool.DrainGraceMs);

    public string Shell => ShellTool.ExeName;

    //a script in the working directory, called the way a brief shows it, each argument a file beside it
    public Task<ShellRun> ScriptAsync(string script, string? argument, CancellationToken ct) =>
        RunAsync($"& {Quoted(Path.Combine(".", script))}{(argument is null ? "" : " " + Quoted(Path.Combine(".", argument)))}", ct);

    public async Task<ShellRun> RunAsync(string command, CancellationToken ct)
    {
        //never outside the sandbox, the script is the model's
        if (!state.On) throw new InvalidOperationException("the sandbox is not on");
        using var launch = SandboxLaunch.Start(state, ShellTool.StartInfo(command, work), PowerShellUtf8.WithPrelude(PlainErrors + command, sandbox: true));
        var proc = launch.Process;
        var (outBuf, errBuf, gate) = (new HeadBuffer(), new HeadBuffer(), new object());
        var drains = Task.WhenAll(ShellTool.Drain(launch.Stdout, outBuf, gate), ShellTool.Drain(launch.Stderr, errBuf, gate));

        var timedOut = false;
        using (var limit = new CancellationTokenSource(bound ?? Bound, clock ?? TimeProvider.System))
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token))
        {
            try { await proc.WaitForExitAsync(either.Token); }
            catch (OperationCanceledException)
            {
                Kill(proc, launch);
                ct.ThrowIfCancellationRequested();
                timedOut = true;
                try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(Grace, CancellationToken.None); }
                catch (TimeoutException) { }
            }
        }

        //a background process the script left can hold the pipes, so take what arrived after the grace
        try { await drains.WaitAsync(Grace, ct); }
        catch (TimeoutException) { }
        //an error names the script by its whole path, which holds the user's own folder, and what a check says goes on a page
        lock (gate) return new ShellRun(proc.HasExited ? proc.ExitCode : -1, outBuf.ToString(),
            errBuf.ToString().Replace(Path.TrimEndingDirectorySeparator(work) + Path.DirectorySeparatorChar, $".{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase), Shell, timedOut);
    }

    //the job ends what the tree's parent links no longer reach. don't dispose its handle, the sandbox holds the same one
    private static void Kill(Process proc, SandboxLaunch launch)
    {
        try { proc.Kill(entireProcessTree: true); }
        catch (Exception) { }   //it ended first
        try { SandboxNative.TerminateJobObject(launch.JobHandle, 1); }
        catch (ObjectDisposedException) { }   //the sandbox closed the job once its last process ended
    }

    private static string Quoted(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
