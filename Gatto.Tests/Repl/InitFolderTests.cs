using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//init writes the gatto folder and its ignore file before its turn, on both faces, and keeps a file already there
[Collection("e2e")]
public sealed class InitFolderTests : IDisposable
{
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-init-folder-").FullName;
    private readonly TextReader _origIn = Console.In;
    private readonly TextWriter _origOut = Console.Out;

    public void Dispose()
    {
        Console.SetIn(_origIn);
        Console.SetOut(_origOut);
        try { Directory.Delete(_cwd, recursive: true); } catch { }
    }

    private string Ignore => Path.Combine(_cwd, ".gatto", ".gitignore");

    private FakeChatClient Plain(string stdin)
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(_cwd), "m");
        var repl = new Gatto.Repl.Repl(loop, new Conversation("sys"), "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"));
        Console.SetOut(new StringWriter());
        Console.SetIn(new StringReader(stdin));
        repl.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        Console.SetOut(_origOut);
        return client;
    }

    private static bool SentInit(FakeChatClient client) =>
        client.Requests.Any(r => r.Messages.Any(m => m.Role == "user" && m.Content == Gatto.Repl.Prompts.InitPrompt.Text));

    //a session that only reads leaves no trace in the project
    [Fact]
    public void A_PLAIN_SESSION_THAT_WRITES_NOTHING_LEAVES_NO_GATTO_FOLDER()
    {
        Plain("/quit\n");

        Assert.False(Directory.Exists(Path.Combine(_cwd, ".gatto")));
    }

    [Fact]
    public void THE_PLAIN_FACE_WRITES_THE_IGNORE_FILE_AND_SENDS_THE_PROMPT()
    {
        var client = Plain("/init\n/quit\n");

        Assert.Equal(Gatto.Core.Home.GattoFolder.ProjectIgnore, File.ReadAllText(Ignore));
        Assert.True(SentInit(client));
        Assert.Contains("Cancel: stop here and leave GATTO.md as it is.", Gatto.Repl.Prompts.InitPrompt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AN_EXISTING_FILE_IS_KEPT_AND_A_GATTO_THAT_IS_A_FILE_STOPS_NOTHING()
    {
        Directory.CreateDirectory(Path.Combine(_cwd, ".gatto"));
        File.WriteAllText(Ignore, "mine\n");
        Plain("/init\n/quit\n");
        Assert.Equal("mine\n", File.ReadAllText(Ignore));

        Directory.Delete(Path.Combine(_cwd, ".gatto"), recursive: true);
        File.WriteAllText(Path.Combine(_cwd, ".gatto"), "a file in the folder's place");
        Assert.True(SentInit(Plain("/init\n/quit\n")));
    }

    [Fact]
    public async Task THE_RICH_FACE_WRITES_THE_IGNORE_FILE_BEFORE_ITS_TURN()
    {
        var h = new RichReplHarness(_cwd, width: 400);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("surveyed"), new StreamEvent.Finished("stop", null));
        h.Keys.Line("/init");
        await h.RunUntilAsync(() => h.Saw("surveyed"));

        Assert.Equal(Gatto.Core.Home.GattoFolder.ProjectIgnore, File.ReadAllText(Ignore));
    }
}
