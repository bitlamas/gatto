using Gatto.Core.Loop;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Roles;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//lines from a pipe change no standing state: a command outside the listings is refused by name, and a message and the listings go on
[Collection("e2e")]
public sealed class PlainNoTerminalTests : IDisposable
{
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-plainpipe-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cwd, true); } catch (IOException) { }
    }

    private (FakeChatClient Client, string Output) Run(string stdin, WildState wild, List<bool> persisted)
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new Gatto.Core.Client.StreamEvent.TextDelta("ok"), new Gatto.Core.Client.StreamEvent.Finished("stop", null));
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(_cwd), "m");
        var repl = new Gatto.Repl.Repl(
            loop, new Conversation("sys"), "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"),
            wild: wild, persistWild: persisted.Add, noTerminal: true);
        var priorIn = Console.In;
        var priorOut = Console.Out;
        var output = new StringWriter();
        Console.SetIn(new StringReader(stdin));
        Console.SetOut(output);
        try { repl.RunAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        finally { Console.SetIn(priorIn); Console.SetOut(priorOut); }
        return (client, output.ToString());
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void WILD_AND_SAVE_ARE_REFUSED_AND_HELP_AND_A_MESSAGE_GO_ON()
    {
        var wild = new WildState();
        var persisted = new List<bool>();

        var (client, output) = Run("/wild\n/wild always\n/save out.md\n/help\nhello\n/quit\n", wild, persisted);

        Assert.Equal(2, Count(output, "/wild runs only at a terminal"));
        Assert.Equal(1, Count(output, "/save runs only at a terminal"));
        Assert.False(wild.On);
        Assert.Empty(persisted);
        Assert.False(File.Exists(Path.Combine(_cwd, "out.md")));
        Assert.Contains("reset the conversation", output, StringComparison.Ordinal);
        var request = Assert.Single(client.Requests);
        Assert.Equal("hello", request.Messages.Last(m => m.Role == "user").Content);
    }

    [Fact]
    public void THE_EXIT_ALIAS_STILL_ENDS_THE_SESSION() =>
        Assert.Empty(Run("/exit\nhello\n", new WildState(), []).Client.Requests);
}
