using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//at rest /context runs through the queue like any command and its screen goes into the transcript
[Collection("e2e")]
public class ContextSlashTests : IDisposable
{
    private readonly TextReader _in = Console.In;
    private readonly TextWriter _out = Console.Out;
    public void Dispose() { Console.SetIn(_in); Console.SetOut(_out); }

    private static async Task<string> Feed(Gatto.Repl.Repl repl, string input)
    {
        var sw = new StringWriter();
        Console.SetOut(sw);
        Console.SetIn(new StringReader(input + "\n/quit\n"));
        await repl.RunAsync(CancellationToken.None);
        return sw.ToString();
    }

    private static Gatto.Repl.Repl Repl(Func<ContextUsageState, ContextInputs>? inputs, Conversation? held = null)
    {
        var client = new FakeChatClient();
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(Path.GetTempPath()), "m");
        return new Gatto.Repl.Repl(loop, held ?? new Conversation("sys"), "generalist", "m", null, client, null, 65_536, Path.GetTempPath(),
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"),
            contextInputs: inputs);
    }

    [Fact]
    public async Task At_rest_the_screen_is_written_with_the_system_and_the_tools_before_any_request()
    {
        var spec = new ToolSpec("read_file", "reads", JsonDocument.Parse("{\"type\":\"object\"}").RootElement);
        var output = await Feed(Repl(_ => new ContextInputs("m", "sys", [new ContextPartText("system prompt", ContextGroup.Prefix, new string('s', 400))],
            [spec], [], new RequestShape([spec], null, null, ReasoningHistory.All), 65_536, null, 1.0, null, null)), "/context");

        Assert.Contains("context · ", output);
        Assert.Contains("before the first request", output);
        Assert.Contains("system prompt", output);
        Assert.Contains("cache  no request yet", output);
    }

    //the loop still names the request of the session before, and a role's opening line is a reply nobody asked a model for
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_CONVERSATION_THAT_SENT_NOTHING_SHOWS_NOTHING_OF_THE_ONE_BEFORE(bool opened)
    {
        var held = new Conversation("sys");
        if (opened) held.AddAssistant("hello there");
        ChatMessage[] before = [new("system", "old"), new("user", new string('u', 4_000)), new("assistant", "yes")];
        var output = await Feed(Repl(_ => new ContextInputs("m", "sys", [new ContextPartText("system prompt", ContextGroup.Prefix, new string('s', 400))],
            [], [], new RequestShape([], null, null, ReasoningHistory.All, before), 65_536, null, 1.0, 5_000,
            "{\"cache_n\":4000,\"prompt_n\":10}", new Usage(5_000, 10)), held), "/context");

        Assert.Contains("before the first request", output);
        Assert.Contains("cache  no request yet", output);
        Assert.DoesNotContain("conversation", output);
    }

    [Fact]
    public async Task Without_the_figures_the_command_says_so()
    {
        var output = await Feed(Repl(null), "/context");
        Assert.Contains(Gatto.Repl.Repl.ContextUnavailable, output);
    }
}
