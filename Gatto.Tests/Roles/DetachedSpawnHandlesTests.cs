using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Gatto.Roles.Serve;

namespace Gatto.Tests.Roles;

//a detached engine must hold no copy of gatto's stdout, or a program reading gatto waits for the server to stop. these swap this process's stdout, so no other test runs meanwhile
[Collection(ProcessStdinCollection.Name)]
public sealed class DetachedSpawnHandlesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-test-").FullName;
    private readonly HttpClient _http = new(new NoNetwork()) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new Xunit.Sdk.XunitException("the spawn reads no server's health");
    }

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { } //a leftover temp folder is untidy and must not fail the test
    }

    private ServeManager Manager() =>
        new(_dir, Path.Combine(_dir, "llama-server.exe"), spawn: null, lookup: null, _http, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));

    //a child that outlives the test's checks, started the way a detached engine is
    private static ProcessStartInfo Lingerer() =>
        new(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

    [Fact]
    public async Task A_detached_engine_does_not_hold_gattos_stdout()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stdout = new StdoutOnAPipe();
        var engine = Manager().DefaultSpawn(Lingerer());
        try
        {
            stdout.LetGo();
            Assert.True(await stdout.EndsWithin(TimeSpan.FromSeconds(10)), "the engine holds gatto's stdout");
        }
        finally { engine.Kill(); }
    }

    //the same child with no guard holds the pipe, so the test above goes red if the guard stops reaching the spawn
    [Fact]
    public async Task A_child_spawned_with_no_guard_holds_the_pipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stdout = new StdoutOnAPipe();
        using var child = Process.Start(Lingerer())!;
        try
        {
            stdout.LetGo();
            Assert.False(await stdout.EndsWithin(TimeSpan.FromSeconds(1)), "the child let go of the pipe, so this test proves nothing");
        }
        finally { child.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void Gattos_stdout_inherits_again_after_the_spawn()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stdout = new StdoutOnAPipe();
        var engine = Manager().DefaultSpawn(Lingerer());
        try { Assert.True(SpawnHandles.Inheritable(stdout.Writer)); }
        finally { engine.Kill(); }
    }
}

//point this process's stdout at a pipe whose write end is inheritable, as a program reading gatto would hand it. dispose puts the old handle back
internal sealed class StdoutOnAPipe : IDisposable
{
    private const int StdOutputHandle = -11;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetStdHandle(int nStdHandle, nint handle);

    private readonly nint _old = GetStdHandle(StdOutputHandle);
    private readonly AnonymousPipeServerStream _pipe = new(PipeDirection.In, HandleInheritability.Inheritable);
    private Task<int>? _read;
    private bool _swapped;

    public nint Writer { get; }

    public StdoutOnAPipe()
    {
        Writer = _pipe.ClientSafePipeHandle.DangerousGetHandle();
        if (!SetStdHandle(StdOutputHandle, Writer))
        {
            var error = Marshal.GetLastWin32Error();
            _pipe.Dispose();
            throw new InvalidOperationException($"SetStdHandle failed with error {error}");
        }
        _swapped = true;
    }

    //gatto exits: the old stdout comes back and this process's copy of the write end closes, so only a child's copy can keep the pipe open
    public void LetGo()
    {
        Restore();
        _pipe.DisposeLocalCopyOfClientHandle();
    }

    //true when the read sees the pipe's end inside the wait, false while some child still holds a write end
    public async Task<bool> EndsWithin(TimeSpan wait)
    {
        _read ??= Task.Run(() => _pipe.Read(new byte[1], 0, 1));
        return await Task.WhenAny(_read, Task.Delay(wait)) == _read && _read.Result == 0;
    }

    private void Restore()
    {
        if (!_swapped) return;
        SetStdHandle(StdOutputHandle, _old);
        _swapped = false;
    }

    //a read still waiting on a child's copy ends when the test kills that child, and the pipe closes after it
    public void Dispose()
    {
        Restore();
        _read?.Wait(TimeSpan.FromSeconds(10));
        _pipe.Dispose();
    }
}
