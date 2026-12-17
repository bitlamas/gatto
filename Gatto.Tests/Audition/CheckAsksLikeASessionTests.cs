using Gatto.Roles.Audition;
using Gatto.Tests.Fakes;
using static Gatto.Tests.Audition.ServedHome;

namespace Gatto.Tests.Audition;

//the check asks the model's server the way a session does, with the profile's key and its whole sampling block
[Collection("e2e")]   //the battery makes gatto-audition-* folders, which a test in that collection counts
public sealed class CheckAsksLikeASessionTests : IDisposable
{
    private readonly ServedHome _home = new();

    public void Dispose() => _home.Dispose();

    private async Task<FakeOpenAiServer> CheckWith(string more)
    {
        var server = new FakeOpenAiServer { PropsResponse = new FakeResponse(Body: """{"default_generation_settings":{"n_ctx":4096}}""") };
        Healthy(server);
        _home.Profile(new Uri(server.BaseUrl).Port, more);
        for (var i = 0; i < 8; i++) server.Enqueue(Says("I can't tell."));
        await AuditionRunner.RunAsync(_home.Home, ModelId, null, CancellationToken.None, _home.Manager(), Waits.Bound);
        return server;
    }

    [Fact]
    public async Task A_KEYED_PROFILE_SENDS_ITS_KEY_TO_THE_PROBE_AND_EVERY_TASK()
    {
        await using var server = await CheckWith(""", "api_key": "a-made-up-key" """);
        var asked = server.Asked.Where(a => a.Path != "/health").ToList();
        Assert.Contains(asked, a => a.Path == "/props");
        Assert.Contains(asked, a => a.Path == "/v1/chat/completions");
        Assert.All(asked, a => Assert.Equal("Bearer a-made-up-key", a.Authorization));
    }

    [Fact]
    public async Task EVERY_TASK_CARRIES_THE_WHOLE_SAMPLING_BLOCK()
    {
        await using var server = await CheckWith(""", "sampling": { "temperature": 0.6, "presence_penalty": 1.5, "max_tokens": 2048 } """);
        Assert.NotEmpty(server.RequestBodies);
        Assert.All(server.RequestBodies, b =>
            Assert.Equal((0.6, 1.5, 2048), (b.GetProperty("temperature").GetDouble(), b.GetProperty("presence_penalty").GetDouble(), b.GetProperty("max_tokens").GetInt32())));
    }
}
