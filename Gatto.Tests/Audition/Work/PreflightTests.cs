using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Gatto.Core.Sandbox;
using Gatto.Core.Tools;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
[Collection("e2e")]
public sealed class PreflightTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-preflight-").FullName;
    private readonly List<SandboxState> _states = [];

    //whatever it found, no folder and no running child of it is left
    public void Dispose()
    {
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Assert.All(_states, state => Assert.Empty(state.Jobs));
        Directory.Delete(_root);
    }

    private static Func<string, SandboxState> Policy(string policy) =>
        root => SandboxState.ForScratch(root, new Dictionary<string, string> { ["PSExecutionPolicyPreference"] = policy });

    private Task<PreflightFound> Run(Func<string, SandboxState> scratch, Func<int, (int, int)>? ports = null, string? script = null, CancellationToken ct = default) =>
        Preflight.RunAsync(_root, new Draw(1), root =>
        {
            Assert.StartsWith(_root, root, StringComparison.Ordinal);
            _states.Add(scratch(root));
            return _states[^1];
        }, ct, script, ports);

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [WindowsFact]
    public async Task A_MACHINE_THAT_CAN_DO_BOTH_PASSES()
    {
        var port = 0;
        var found = await Run(Policy("Bypass"), p => { port = p; return (p, p); });
        Assert.Equal((Refusal.None, null, null), (found.Refusal, found.Line, found.Unreached));
        Assert.Empty(found.Policies);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }

    [WindowsFact]
    public async Task A_MACHINE_THAT_REFUSES_SCRIPTS_IS_SAID_WITH_ITS_POLICIES()
    {
        var found = await Run(Policy("Restricted"));
        Assert.Equal(Refusal.Script, found.Refusal);
        Assert.StartsWith(ShellTool.ExeName + ": ", found.Line, StringComparison.Ordinal);
        Assert.Contains("about_Execution_Policies", found.Line, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, found.Line, StringComparison.OrdinalIgnoreCase);
        //a portable PowerShell 7 can't load the command that lists them, and then there are none to show
        if (ShellTool.ExeName == "powershell.exe") Assert.Equal(5, found.Policies.Count);
        Assert.All(found.Policies, row => Assert.Matches(@"^\w+: \w+$", row));
        if (found.Policies.Count > 0) Assert.Contains("Process: Restricted", found.Policies);
        Assert.Null(found.Unreached);
    }

    //a script that fails for a reason of its own is no matter of policy, and one that ends well without its word didn't run as written
    [WindowsTheory]
    [InlineData("throw 'the disk is full'", "the disk is full")]
    [InlineData("Write-Output 'another word'", "failed and said nothing")]
    [InlineData("", "failed and said nothing")]
    public async Task ANOTHER_FAILURE_OF_THE_SCRIPT_SHOWS_NO_POLICIES(string script, string line)
    {
        var found = await Run(Policy("Bypass"), script: script);
        Assert.Equal(Refusal.Script, found.Refusal);
        Assert.Contains(line, found.Line, StringComparison.Ordinal);
        Assert.Empty(found.Policies);
        Assert.Null(found.Unreached);
    }

    //the word is the first thing the run draws
    [WindowsFact]
    public async Task A_SCRIPT_THAT_SAYS_ITS_WORD_AND_FAILS_DID_NOT_RUN()
    {
        var found = await Run(Policy("Bypass"), script: $"Write-Output '{new Draw(1).Token()}'\nexit 3\n");
        Assert.Equal(Refusal.Script, found.Refusal);
        Assert.Equal(Refusal.None, (await Run(Policy("Bypass"), script: $"Write-Output '{new Draw(1).Token()}'\n")).Refusal);
    }

    [WindowsFact]
    public async Task A_CALL_THAT_DOES_NOT_ARRIVE_REFUSES_NOTHING()
    {
        var found = await Run(Policy("Bypass"), port => (port, ClosedPort()));
        Assert.Equal((Refusal.None, null), (found.Refusal, found.Line));
        Assert.StartsWith(ShellTool.ExeName + ": Invoke-RestMethod", found.Unreached, StringComparison.Ordinal);
    }

    //a proxy can answer in the service's place, and W4 would then talk to the proxy
    [WindowsFact]
    public async Task AN_ANSWER_THAT_IS_NOT_THE_SERVICES_IS_NO_ARRIVAL()
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var answered = Task.Run(async () =>
        {
            using var caller = await other.AcceptTcpClientAsync();
            var stream = caller.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"u8.ToArray());
        });
        var found = await Run(Policy("Bypass"), port => (port, ((IPEndPoint)other.LocalEndpoint).Port));
        await answered;
        Assert.Equal((Refusal.None, ShellTool.ExeName + ": failed and said nothing"), (found.Refusal, found.Unreached));
    }

    //gatto's own service not answering is gatto's fault, and no sentence about this machine's shell follows from it
    [WindowsFact]
    public async Task A_SERVICE_GATTO_CANNOT_REACH_ITSELF_IS_AN_EXCEPTION() =>
        await Assert.ThrowsAsync<SocketException>(() => Run(Policy("Bypass"), port => (ClosedPort(), port)));

    [WindowsFact]
    public async Task A_FOLDER_THAT_CANNOT_TAKE_THE_GRANT_IS_A_REFUSAL_OF_ITS_OWN()
    {
        var found = await Run(root => SandboxState.ForScratchPlantedBy(root, folder => throw new SandboxPlantException(folder, new UnauthorizedAccessException("Access is denied"))));
        Assert.Equal(Refusal.Folder, found.Refusal);
        Assert.StartsWith("sandbox did not start: ", found.Line, StringComparison.Ordinal);
        Assert.Contains("Access is denied", found.Line, StringComparison.Ordinal);
        Assert.Empty(found.Policies);
    }

    [WindowsFact]
    public async Task A_STOP_LEAVES_NOTHING()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Policy("Bypass"), port => { stop.Cancel(); return (port, port); }, ct: stop.Token));
    }
}
