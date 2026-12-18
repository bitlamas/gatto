using System.Text.Json;
using Gatto.Cli;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//the client's wire is fixed with its address, so a role on the same address that speaks the other wire is refused like a role on another address
[Collection("e2e")]
public class WireRoleRefusalTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-wire-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-wire-cwd-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public WireRoleRefusalTests()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
        Console.SetOut(_out);
        Console.SetError(_err);
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    //two endpoints on one address, a on the chat wire and b on the responses wire, and a launch on a through default_endpoint since -e would win over a role
    private void TwoWires(FakeOpenAiServer server)
    {
        Directory.CreateDirectory(Path.Combine(_home, "extensions"));
        File.WriteAllText(Path.Combine(_home, "extensions", "pair.csx"),
            "Gatto.Endpoint(\"a\", \"" + server.BaseUrl + "\", models: new[] { \"m1\" });\n" +
            "Gatto.Endpoint(\"b\", \"" + server.BaseUrl + "\", models: new[] { \"m1\" }, wire: \"responses\");");
        Support.AcceptedHome.AcceptAll(_home);
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{\"endpoints\":{\"local\":{}},\"default_endpoint\":\"a\"}");
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", "other.json"), "{\"endpoint\":\"b\",\"model\":\"m1\"}");
    }

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":" + (finish is null ? "null" : "\"" + finish + "\"") + "}]}\n\n";

    [Fact]
    public async Task RoleSwitch_same_address_other_wire_is_refused()
    {
        await using var server = new FakeOpenAiServer();
        TwoWires(server);
        Console.SetIn(new StringReader("/role other\n/quit\n"));

        Assert.Equal(0, await GattoApp.RunAsync(Array.Empty<string>()));

        var output = _out.ToString();
        Assert.Contains("Restart gatto to switch endpoints", output);
        Assert.DoesNotContain("role: other", output);
    }

    [Fact]
    public async Task RunAgent_role_on_same_address_other_wire_is_refused()
    {
        await using var server = new FakeOpenAiServer();
        TwoWires(server);
        var call = JsonSerializer.Serialize(JsonSerializer.Serialize(new { role = "other", task = "look" }));
        server.Enqueue(new FakeResponse(Frames: new[]
        {
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"run_agent\",\"arguments\":" + call + "}}]}"),
            Chunk("{}", "tool_calls"),
            "data: [DONE]\n\n",
        }));
        server.Enqueue(new FakeResponse(Frames: new[] { Chunk("{\"content\":\"done\"}", "stop"), "data: [DONE]\n\n" }));

        Assert.Equal(0, await GattoApp.RunAsync(new[] { "-p", "go", "--yes" }));

        var tool = server.LastRequestBody!.Value.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.Contains("role 'other' wants endpoint 'b', this session is on 'a'", tool.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Launch_on_the_responses_wire_sends_the_session_id_as_cache_key()
    {
        await using var server = new FakeOpenAiServer();
        TwoWires(server);
        server.Enqueue(ResponsesStreams.Pong());

        Assert.Equal(0, await GattoApp.RunAsync(new[] { "-p", "hi", "-e", "b", "--yes" }));

        var transcript = Directory.EnumerateFiles(_home, "*.jsonl", SearchOption.AllDirectories)
            .Single(f => !f.EndsWith(".ledger.jsonl", StringComparison.Ordinal) && File.ReadAllText(f).Contains("\"session_id\""));
        var system = File.ReadLines(transcript).Select(l => JsonDocument.Parse(l).RootElement)
            .First(r => r.TryGetProperty("role", out var role) && role.GetString() == "system");
        var id = system.GetProperty("session_id").GetString();
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Equal(id, server.LastRequestBody!.Value.GetProperty("prompt_cache_key").GetString());
    }
}
