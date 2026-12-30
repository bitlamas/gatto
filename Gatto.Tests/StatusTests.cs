using System.Net;
using Gatto.Cli;
using Gatto.Cli.Diagnose;

namespace Gatto.Tests;

//gatto status: the endpoint, model and role defaults, the serve state and the session count for this folder. no test opens a network
public class StatusTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-status-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-status-cwd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
        try { Directory.Delete(_cwd, recursive: true); } catch { }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));   //the health probe answers as if no server is recorded
    }

    [Fact]
    public async Task NoConfig_SurfacesTheLoadFailureAndDoesNotThrow()
    {
        var output = new StringWriter();

        var exit = await Status.RunAsync(_home, _cwd, output, new HttpClient(new FakeHandler()), 200, CancellationToken.None);

        Assert.Equal(0, exit);
        var text = output.ToString();
        //the command banner already names status, so this screen must not name it twice. a missing config is reported rather than thrown
        Assert.DoesNotContain("gatto — status", text);
        Assert.Contains("gatto.json:", text);   //the load failure shows on the screen
        Assert.Contains("sessions for this project: 0", text);
    }

    [Fact]
    public async Task A_default_endpoint_outside_gatto_json_says_an_extension_may_contribute_it()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{}},"default_endpoint":"acme"}
            """);
        var output = new StringWriter();

        await Status.RunAsync(_home, _cwd, output, new HttpClient(new FakeHandler()), 200, CancellationToken.None);

        Assert.Contains("endpoint: acme (not in gatto.json, an extension may contribute it)", output.ToString());
    }

    //the connect road's home: the server is the user's, so gatto serve start is not the remedy
    [Fact]
    public async Task A_default_endpoint_gatto_does_not_serve_gets_no_serve_start_hint()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{},"server":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"server"}
            """);
        var output = new StringWriter();

        await Status.RunAsync(_home, _cwd, output, new HttpClient(new FakeHandler()), 200, CancellationToken.None);

        var text = output.ToString();
        Assert.Contains("not serving", text);
        Assert.Contains("gatto runs no server for the default endpoint 'server'", text);   //the separator between them is the home's glyph set
        Assert.DoesNotContain("gatto serve start", text);
    }

    [Fact]
    public async Task WithConfig_ShowsEndpointModelAndNotServing()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"}
            """);
        var output = new StringWriter();

        var exit = await Status.RunAsync(_home, _cwd, output, new HttpClient(new FakeHandler()), 200, CancellationToken.None);

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("endpoint: local (http://127.0.0.1:1235)", text);
        Assert.Contains("default model: test-model", text);
        Assert.Contains("role: default (override with gatto <role>)", text);
        Assert.Contains("not serving", text);   //with no record the serve state reads as not serving
        Assert.Contains("sessions for this project: 0", text);
    }

    private sealed class LiveProc(int pid) : Gatto.Roles.Serve.ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public void Kill() => throw new Xunit.Sdk.XunitException("status stops no server");
    }

    //the table lays out at the screen's width at a terminal and at 200 through a pipe, so the long id wraps only at the terminal
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_status_command_lays_the_table_out_at_the_contexts_width(bool interactive)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{"base_url":"http://127.0.0.1:9"}},"default_endpoint":"local"}""");
        const string longId = "an-invented-model-whose-id-runs-past-sixty-columns-of-a-terminal";
        Gatto.Tests.Fakes.ServeRecords.Plant(_home, longId, $$"""{"pid":7001,"model":"{{longId}}","port":1235,"started":"2026-09-15T12:00:00Z"}""");
        Gatto.Tests.Fakes.ServeRecords.Plant(_home, "b-model", """{"pid":7002,"model":"b-model","port":1236,"started":"2026-09-15T12:00:00Z"}""");
        using var scope = GattoApp.ManagerScope((home, binary) => new Gatto.Roles.Serve.ServeManager(home, binary, spawn: null,
            lookup: pid => pid is 7001 or 7002 ? new LiveProc(pid) : null,
            http: new HttpClient(new FakeHandler()) { Timeout = Timeout.InfiniteTimeSpan },
            pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30)));
        var output = new StringWriter();
        var ctx = new CommandContext(output, _home, interactive, Theme: null,
            Screen: new Gatto.Terminal.Tests.Fakes.RecordingSurface { Width = 60 });

        Assert.Equal(0, await StatusCommand.RunStatusAsync(ctx));

        var rows = output.ToString().Split('\n');
        Assert.Contains(rows, r => r.Contains("b-model", StringComparison.Ordinal));
        Assert.Equal(!interactive, rows.Any(r => r.Contains(longId, StringComparison.Ordinal)));
    }

    private async Task<string> StatusOnContributed(params (string Name, string Json)[] companions)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{}},"default_endpoint":"hosted"}""");
        Directory.CreateDirectory(Path.Combine(_home, "extensions"));
        foreach (var (name, json) in companions) File.WriteAllText(Path.Combine(_home, "extensions", name + ".json"), json);
        var output = new StringWriter();
        Assert.Equal(0, await Status.RunAsync(_home, _cwd, output, new HttpClient(new FakeHandler()), 200, CancellationToken.None));
        return output.ToString();
    }

    [Fact]
    public async Task The_status_names_a_contributed_default_endpoints_companion_model_and_file()
    {
        var text = await StatusOnContributed(("hostext", """{"defaults":{"hosted":{"model":"h1"}}}"""));

        Assert.Contains($"default model: h1 ({Path.Combine("extensions", "hostext.json")})", text);
    }

    [Fact]
    public async Task The_status_names_two_companions_and_doctor()
    {
        var text = await StatusOnContributed(
            ("alpha", """{"defaults":{"hosted":{"model":"a1"}}}"""),
            ("beta", """{"defaults":{"hosted":{"model":"b1"}}}"""));

        Assert.Contains("default model: (none; 2 companion files carry hosted, see gatto doctor)", text);
    }

    [Fact]
    public async Task The_status_with_no_companion_says_none()
    {
        var text = await StatusOnContributed();

        Assert.Contains("default model: (none)", text);
    }
}
