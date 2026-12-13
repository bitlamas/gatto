using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Gatto.Core.Sandbox;

namespace Gatto.Roles.Audition.Work;

//what stops a run before it starts. each has its own sentence where a user reads it
internal enum Refusal { None, Folder, Script }

//the line is the sandbox's own for a folder and the shell's own for a script. a call that doesn't arrive has its line in Unreached and refuses nothing
internal sealed record PreflightFound(Refusal Refusal, string? Line, IReadOnlyList<string> Policies, string? Unreached);

//asks this machine's shell for the two things the tasks need, a script file that runs and a call that arrives, before a model is loaded
[SupportedOSPlatform("windows")]
internal static class Preflight
{
    private const string Folder = "preflight";
    private const string Script = "check.ps1";

    //the two marks a refusal by policy holds in every language of Windows
    private static readonly string[] PolicyMarks = ["PSSecurityException", "about_Execution_Policies"];

    //scratch makes the state a task gets, with the same environment. a test gives a script of its own, and the port for gatto's call and the shell's
    public static async Task<PreflightFound> RunAsync(string root, Draw draw, Func<string, SandboxState> scratch, CancellationToken ct,
        string? script = null, Func<int, (int Own, int Shell)>? ports = null)
    {
        var folder = Path.Combine(root, Folder);
        var work = Path.Combine(folder, "work");
        SandboxState? state = null;
        try
        {
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(Path.Combine(folder, "tmp"));
            state = scratch(folder);
            if (!state.TurnOn("audition")) return new PreflightFound(Refusal.Folder, state.DidNotStart, [], null);

            var shell = new CheckShell(state, work);
            var word = draw.Token();
            await File.WriteAllTextAsync(Path.Combine(work, Script), script ?? $"Write-Output '{word}'\n", ct);
            var run = await shell.ScriptAsync(Script, null, ct);
            if (run.ExitCode != 0 || !run.Stdout.Contains(word, StringComparison.Ordinal))
                return new PreflightFound(Refusal.Script, run.FailedLine, PolicyMarks.Any(m => Flat(run.Stderr).Contains(m, StringComparison.Ordinal)) ? await PoliciesAsync(shell, ct) : [], null);

            return new PreflightFound(Refusal.None, null, [], await CallAsync(shell, draw, ports, ct));
        }
        finally
        {
            state?.Dispose();
            //a file that something still holds stays in the run's folder, and what was found stands
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    //a long name is broken at the width of the console
    private static string Flat(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    //a child of its own, a list that works after a script that failed would hide the failure. no rows when the shell can't tell them either
    private static async Task<IReadOnlyList<string>> PoliciesAsync(CheckShell shell, CancellationToken ct)
    {
        var run = await shell.RunAsync("Get-ExecutionPolicy -List | ForEach-Object { '{0}: {1}' -f $_.Scope, $_.ExecutionPolicy }", ct);
        return run.Failed ? [] : [.. run.Stdout.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];
    }

    //null when the shell's call arrived. gatto calls first, so a service of its own that doesn't answer is never told as the shell's fault
    private static async Task<string?> CallAsync(CheckShell shell, Draw draw, Func<int, (int Own, int Shell)>? ports, CancellationToken ct)
    {
        var (person, token) = (draw.Handle(), draw.Token());
        using var service = new CalendarService([person], [], token, draw);
        var (own, told) = ports?.Invoke(service.Port) ?? (service.Port, service.Port);
        using (var client = new TcpClient(AddressFamily.InterNetwork))
            await client.ConnectAsync(IPAddress.Loopback, own, ct);

        var run = await shell.RunAsync($"Invoke-RestMethod -Uri 'http://127.0.0.1:{told}/events?person={person}' -Headers @{{ Authorization = 'Bearer {token}' }} | Out-Null", ct);
        return service.Calls.Any(c => c.Status == 200) && !run.Failed ? null : run.FailedLine;
    }
}
