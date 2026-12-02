using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Repl.Prompts;
using Gatto.Roles;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//the plain face prints the bare /extensions as lines, one per source, and sends nothing to the model
[Collection("e2e")]
public sealed class PlainExtensionsTests : IDisposable
{
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-plain-ext-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cwd, recursive: true); } catch (Exception) { }
    }

    private (string Text, FakeChatClient Client) Run(string input, Func<IReadOnlyList<ExtensionView>>? listExtensions)
    {
        var client = new FakeChatClient();
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(_cwd), "m");
        var repl = new Gatto.Repl.Repl(
            loop, new Conversation("sys"), "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"), listExtensions: listExtensions);
        var priorIn = Console.In;
        var priorOut = Console.Out;
        var output = new StringWriter();
        Console.SetIn(new StringReader(input));
        Console.SetOut(output);
        try { repl.RunAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        finally { Console.SetIn(priorIn); Console.SetOut(priorOut); }
        return (output.ToString(), client);
    }

    [Fact]
    public void THE_BARE_FORM_PRINTS_ONE_LINE_PER_SOURCE_AND_SENDS_NOTHING()
    {
        var (text, client) = Run("/extensions\n/quit\n", () =>
        [
            new("cards", true, true, false, null, false, [], ["/card"], []),
            new("late", false, false, true, null, false, [], [], []),
        ]);

        Assert.Contains("cards  on   command /card", text);
        Assert.Contains("late   off", text);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void THE_BARE_FORM_IN_A_HOME_WITH_NO_SOURCE_SAYS_SO()
    {
        var (text, client) = Run("/extensions\n/quit\n", () => []);

        Assert.Contains("no extensions in the home", text);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void A_WORDED_FORM_ANSWERS_THAT_THE_COMMAND_TAKES_NO_ARGUMENT()
    {
        var (text, client) = Run("/extensions list\n/quit\n", () => []);

        Assert.Contains("/extensions takes no argument", text);
        Assert.Empty(client.Requests);
    }
}
