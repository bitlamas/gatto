using System.Reflection;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//the manager's client carries no timeout, so each health read holds a deadline of its own
public class ServeManagerReadDeadlineTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-serve-deadline-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    //a handler that holds every request until its token fires, as a server that never answers would
    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable, the delay ends only by its token");
        }
    }

    //a live server of ours, so the wait reads its health rather than calling it dead
    private sealed class Live : ServeManager.IServeProcess
    {
        public int Pid => 4242;
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public void Kill() { }
    }

    [Fact]
    public async Task A_HEALTH_READ_THAT_NEVER_ANSWERS_ENDS_AT_ITS_OWN_DEADLINE()
    {
        using var http = new HttpClient(new SilentHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        ServeRecords.Plant(_home, "m", """{"pid":4242,"model":"m","port":41999,"started":"2026-09-15T12:00:00Z"}""");
        var manager = new ServeManager(_home, Path.Combine(_home, "llama-server.exe"), spawn: null,
            lookup: pid => pid == 4242 ? new Live() : null, http, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1));

        //an untimed client over a silent server, so only the read's own deadline can end this read
        var read = manager.AwaitReadyAsync("m", TimeSpan.Zero, null, CancellationToken.None);
        var first = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.True(ReferenceEquals(read, first), "the health read never ended, so nothing bounds it but the client");
        Assert.Equal(ServerReadiness.StillLoading, await read);
    }

    [Fact]
    public void THE_DEFAULT_CLIENT_CARRIES_NO_TIMEOUT()
    {
        var manager = new ServeManager(_home, Path.Combine(_home, "llama-server.exe"));
        var field = typeof(ServeManager).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var client = Assert.IsType<HttpClient>(field!.GetValue(manager));

        //a timeout on the client is a budget beneath every caller's token, and a linked token cannot lengthen it
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }
}
