using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Gatto.Core.Tools;

public sealed class ShellTool : ITool
{
    //the REPL's one-line error preview must skip this marker, a command with no stdout starts the result with it
    public const string StderrMarker = "--- stderr ---";

    //the note a result carries when a background child kept the pipe open, one source for the tool and the parser
    public const string PipeHeldNote = "(a background child still holds the output pipe; showing output captured so far)";

    //how long the drains wait for EOF after the process exits. generous for a flush, tiny against a turn hung on a grandchild's inherited handle
    internal const int DrainGraceMs = 5_000;

    //a killed command's gloss, which the shell block reads to word its row and open on what the command printed
    public const string TimedOutGloss = "timed out";

    //the first line of a background call's result where no registry exists, so the model reads that it waited on the command
    public const string ForegroundNote = "(background is not available here; the command ran in the foreground)";

    public string Name => "shell";
    public string Description => "Run a " + (OperatingSystem.IsWindows() ? "PowerShell" : "bash") + " command in the working directory; timeout_ms defaults to 120000 in the foreground, background true returns at once and the output arrives when the command ends, so a long command goes in the background.";
    public JsonElement ParametersSchema => ToolArgs.Schema("""
        {"type":"object","properties":{"command":{"type":"string"},"timeout_ms":{"type":"integer"},"background":{"type":"boolean"}},"required":["command"]}
        """);

    private static readonly Lazy<string> Exe = new(() =>
    {
        if (!OperatingSystem.IsWindows()) return File.Exists("/bin/bash") ? "/bin/bash" : "bash";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (dir.Length > 0 && File.Exists(Path.Combine(dir.Trim(), "pwsh.exe")))
                return "pwsh.exe";
        return "powershell.exe";
    });

    //the shell every call runs, which a check names beside what its script printed
    internal static string ExeName => Exe.Value;

    //the shell's start settings, in one place a test can read. stdin is redirected and closed right away, so a command that reads it gets an EOF at once
    internal static ProcessStartInfo StartInfo(string command, string cwd,
        Gatto.Core.SessionIdentity? session = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Exe.Value,
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        PowerShellUtf8.PinReadEncoding(psi);   //read side: decode both pipes as UTF-8
        //the session is set per call, since /new and a resume change it inside one process. with none, an inherited value is removed rather than passed on
        if (session is { } live)
        {
            psi.Environment[Gatto.Core.SessionIdentity.IdVariable] = live.IdText;
            psi.Environment[Gatto.Core.SessionIdentity.StartVariable] = live.StartText;
            if (live.Name is { } name) psi.Environment[Gatto.Core.SessionIdentity.NameVariable] = name;
            else psi.Environment.Remove(Gatto.Core.SessionIdentity.NameVariable);
        }
        else
        {
            psi.Environment.Remove(Gatto.Core.SessionIdentity.IdVariable);
            psi.Environment.Remove(Gatto.Core.SessionIdentity.StartVariable);
            psi.Environment.Remove(Gatto.Core.SessionIdentity.NameVariable);
        }
        if (!OperatingSystem.IsWindows())
        {
            //no startup file of the user's runs, so a command means the same on every machine. BASH_ENV would name one even here
            psi.Environment.Remove("BASH_ENV");
            foreach (var arg in new[] { "--noprofile", "--norc", "-c", command }) psi.ArgumentList.Add(arg);
            return psi;
        }
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        //read-side decode alone is not enough, PS 5.1 writes redirected stdout through the OEM codepage. CJK becomes question marks before we read it
        psi.ArgumentList.Add(PowerShellUtf8.WithPrelude(command));
        return psi;
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
    {
        var command = ToolArgs.RequiredString(args, "command");
        var background = ToolArgs.OptionalBool(args, "background");
        var timeoutMs = ToolArgs.OptionalInt(args, "timeout_ms");

        if (background && ctx.Tasks is { } tasks)
        {
            //the registry owns the child from here, its drains run under the registry's token and never the turn's
            var started = Launch(command, ctx);
            var n = tasks.Start(started, command, timeoutMs);
            return new ToolResult($"started in the background as task {n}. Its output and exit code arrive when it ends.", Gloss: $"background {n}");
        }

        //with no registry the flag runs the command as any other call, and the result says so first
        var note = background ? ForegroundNote + "\n" : "";
        return await RunForegroundAsync(command, timeoutMs ?? 120_000, note, ctx, ct);
    }

    //a started child and what its result needs, the scope disposing the sandbox launch's pipes when there is one
    internal sealed record Started(Process Process, StreamReader Stdout, StreamReader Stderr, IDisposable? Scope,
        Gatto.Core.Sandbox.SandboxNative.JobHandle? Job, string? SandboxProject, IReadOnlyList<string>? SandboxRoots, bool Scratch = false);

    //the one start for both paths, under the sandbox token when the mode is on
    private static Started Launch(string command, IToolContext ctx)
    {
        var startInfo = StartInfo(command, ctx.Cwd, ctx.Session);
        if (OperatingSystem.IsWindows() && ctx.Sandbox is { On: true } box)
        {
            //the same child under the sandbox token, stdin already closed by the launch
            var launch = Gatto.Core.Sandbox.SandboxLaunch.Start(box, startInfo, PowerShellUtf8.WithPrelude(command, sandbox: true));
            return new Started(launch.Process, launch.Stdout, launch.Stderr, launch, launch.JobHandle, box.Project ?? ctx.Cwd, box.Roots, box.Scratch);
        }
        if (OperatingSystem.IsLinux() && ctx.Sandbox is { On: true } wall)
        {
            var behind = wall.LaunchLinux(startInfo);
            behind.StandardInput.Close();
            return new Started(behind, behind.StandardOutput, behind.StandardError, null, null, wall.Project ?? ctx.Cwd, wall.Roots);
        }
        //a question such as sudo's for a password would go unseen, and the keys typed to it would reach gatto as a message
        if (!OwnSession.Wrap(startInfo))
            throw new InvalidOperationException("commands need the setsid program, which the util-linux package has");
        var proc = Process.Start(startInfo)!;
        if (OperatingSystem.IsLinux()) ShellChildren.Add(proc);
        //stdin is closed at once, so a command that waits for input gets an EOF
        proc.StandardInput.Close();
        return new Started(proc, proc.StandardOutput, proc.StandardError, null, null, null, null);
    }

    private static async Task<ToolResult> RunForegroundAsync(string command, int timeoutMs, string note, IToolContext ctx, CancellationToken ct)
    {
        var (proc, stdout, stderr, sandboxed, _, sandboxProject, sandboxRoots, scratch) = Launch(command, ctx);
        using var launchScope = sandboxed;
        using var processScope = proc;
        //chunked drains rather than ReadToEndAsync, a grandchild keeps the pipe open so EOF can never come. no await here may be bounded only by the session token
        var outBuf = new HeadBuffer();
        var errBuf = new HeadBuffer();
        var gate = new object();
        var stdoutTask = Drain(stdout, outBuf, gate);
        var stderrTask = Drain(stderr, errBuf, gate);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            OwnSession.End(proc.Id);
            if (ct.IsCancellationRequested) throw;
            timedOut = true;
            //the kill returns before the exit, and the exit code is read below, so wait for it under the drain's own bound
            using var killWait = new CancellationTokenSource(DrainGraceMs);
            try { await proc.WaitForExitAsync(killWait.Token); } catch (OperationCanceledException) { }
        }

        //a kill that outlived its wait has no exit code to read, the timed-out text writes none anyway
        var exit = proc.HasExited ? proc.ExitCode : -1;

        //the drains can still be blocked after the process exits, so wait a short grace and take what arrived. the turn must not wait on a reader that is still blocked
        var pipeHeld = false;
        using (var drain = ctx.Trace.Open(Trace.ShellDrain, ctx.TraceParent))
        {
            var drainFrom = ctx.Trace.Enabled ? Stopwatch.GetTimestamp() : 0;
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromMilliseconds(DrainGraceMs), ct);
            }
            catch (TimeoutException)
            {
                pipeHeld = true;
            }
            drain.Set("exit", exit);
            if (ctx.Trace.Enabled) drain.Set("drain_us", (Stopwatch.GetTimestamp() - drainFrom) * 1_000_000 / Stopwatch.Frequency);
            drain.Set("background_child", pipeHeld ? 1 : 0);
        }

        string outText, errText;
        lock (gate) { outText = outBuf.ToString(); errText = errBuf.ToString(); }
        if (timedOut)
        {
            //what the command printed before the kill is often the part that says why it hung
            var kept = Compose(outText, errText, exit, pipeHeld, sandboxProject, sandboxRoots, timedOut: true, scratch);
            var head = $"command timed out after {timeoutMs}ms, killed";
            return new ToolResult(note + (kept.Length > 0 ? head + "; output so far:" + Environment.NewLine + kept : head + "; no output"),
                IsError: true, Gloss: TimedOutGloss);
        }
        var text = note + Compose(outText, errText, exit, pipeHeld, sandboxProject, sandboxRoots, scratch: scratch);
        if (sandboxProject is not null && !OperatingSystem.IsWindows() && Gatto.Core.Sandbox.SandboxRefusal.LeavesRunning(command))
            text += Environment.NewLine + Gatto.Core.Sandbox.SandboxRefusal.EndedLine;
        return new ToolResult(text, IsError: exit != 0, Gloss: $"exit {exit}");
    }

    //the result text from what the pipes gave, in one place, so a foreground call and a background task's end cannot read differently
    internal static string Compose(string stdout, string stderr, int exitCode, bool pipeHeld,
        string? sandboxProject, IReadOnlyList<string>? sandboxRoots, bool timedOut = false, bool scratch = false)
    {
        var outText = stdout.TrimEnd();
        var errText = stderr.TrimEnd();
        var sb = new StringBuilder(outText);
        if (errText.Length > 0) sb.AppendLine().AppendLine(StderrMarker).Append(errText);
        //the model reads why the write failed, the error itself stays and so does the exit code's verdict
        if (sandboxProject is not null && (OperatingSystem.IsLinux() ? Gatto.Core.Sandbox.SandboxRefusal.LinuxNote(errText, sandboxProject, sandboxRoots?[^1])
                : Gatto.Core.Sandbox.SandboxRefusal.Note(errText, sandboxProject, sandboxRoots, scratch)) is { } refusal)
            sb.AppendLine().Append(refusal);
        if (pipeHeld) sb.AppendLine().Append(PipeHeldNote);
        if (exitCode != 0 && !timedOut) sb.AppendLine().Append($"(exit code {exitCode})");   //a killed command's exit code is gatto's
        return ToolArgs.HeadCap(sb.ToString(), OutputCap);
    }

    //the most a result shows, so no stream needs to keep more than this while it drains
    internal const int OutputCap = 50_000;

    //read the stream in chunks on a thread of its own. a pipe read blocks, and a busy pool would hold the last read past the grace. the caller snapshots the buffer under the same gate, so a late drain is harmless
    internal static Task Drain(StreamReader reader, HeadBuffer into, object gate)
    {
        var done = new TaskCompletionSource(); //completes on the drain thread, so a busy pool cannot delay the drain's end past the grace
        var thread = new Thread(() =>
        {
            try
            {
                var buf = new char[4096];
                int n;
                while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                    lock (gate) into.Append(buf.AsSpan(0, n));
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "gatto shell drain" };
        thread.Start();
        return done.Task;
    }
}

//one stream's output kept to the head a result can show, so a flood cannot grow memory with it. the first char past the head that is not whitespace is kept too, so the composed text cuts where the whole output would
internal sealed class HeadBuffer
{
    private readonly StringBuilder _head = new();
    private char? _beyond;

    //every char the stream gave, kept or not, so a screen still sees the output grow
    public long Received { get; private set; }

    public void Append(ReadOnlySpan<char> chunk)
    {
        Received += chunk.Length;
        var take = Math.Min(Math.Max(ShellTool.OutputCap - _head.Length, 0), chunk.Length);
        _head.Append(chunk[..take]);
        if (_beyond is not null) return;
        foreach (var c in chunk[take..])
            if (!char.IsWhiteSpace(c)) { _beyond = c; return; }
    }

    public override string ToString() => _beyond is { } c ? _head.ToString() + c : _head.ToString();
}
