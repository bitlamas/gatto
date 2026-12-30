using System.Text.Json;
using Gatto.Cli;
using Gatto.Tests.Fakes;
using Xunit;

namespace Gatto.Tests;

//inside one turn each request must open with the request before it, byte for byte, or the server reads the whole prompt again
[Collection("e2e")]
public sealed class RequestPrefixTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-prefix-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-prefix-cwd-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    private void Home(FakeOpenAiServer server, string reasoningHistory, int context)
    {
        var modelDir = Path.Combine(_home, "models", "test-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""{"files":[{"path":"m.gguf","active":true}],"port":1235,"context":{{context}},"reasoning_history":"{{reasoningHistory}}"}""");
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"local":{"base_url":"{{{server.BaseUrl}}}"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"}""");
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
    }

    private static string Chunk(string deltaJson, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    //one round that thinks, then reads a file
    private static FakeResponse Read(string id, string file) => new(Frames: new[]
    {
        Chunk($"{{\"reasoning_content\":\"thinking before {id}\"}}"),
        Chunk($"{{\"tool_calls\":[{{\"index\":0,\"id\":\"{id}\",\"type\":\"function\",\"function\":{{\"name\":\"read_file\",\"arguments\":{JsonSerializer.Serialize(JsonSerializer.Serialize(new { path = file }))}}}}}]}}"),
        Chunk("{}", finish: "tool_calls"),
        "data: [DONE]\n\n",
    });

    private static FakeResponse Answer() => new(Frames: new[] { Chunk("{\"content\":\"answer\"}"), Chunk("{}", finish: "stop"), "data: [DONE]\n\n" });

    private static async Task Run(params string[] args)
    {
        Console.SetOut(new StringWriter());
        Console.SetError(new StringWriter());
        Assert.Equal(0, await GattoApp.RunAsync(args));
    }

    //tool results and the reasoning that came with their calls join the history under both policies without moving a byte already sent
    [Theory]
    [InlineData("all", true)]
    [InlineData("none", false)]
    public async Task EACH_ROUND_OPENS_WITH_THE_ROUND_BEFORE_IT(string reasoningHistory, bool reasoningRides)
    {
        await using var server = new FakeOpenAiServer();
        Home(server, reasoningHistory, context: 65536);
        File.WriteAllText(Path.Combine(_cwd, "a.txt"), "first file\n");
        File.WriteAllText(Path.Combine(_cwd, "b.txt"), "second file\n");
        server.Enqueue(Read("c1", "a.txt"));
        server.Enqueue(Read("c2", "b.txt"));
        server.Enqueue(Answer());

        await Run("-p", "read both");

        var bodies = server.RequestBodies;
        Assert.Equal(3, bodies.Count);
        ResumeEqualityTests.AssertPrefix(bodies[0], bodies[1]);
        ResumeEqualityTests.AssertPrefix(bodies[1], bodies[2]);
        Assert.Contains("second file", bodies[2].GetRawText());
        Assert.Equal(reasoningRides, bodies[2].GetRawText().Contains("thinking before c1", StringComparison.Ordinal));
    }
}
