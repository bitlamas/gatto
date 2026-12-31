using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Terminal;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//a command that sends a prompt keeps the line typed beside it: a rebuilt session draws the line, and the model still reads the prompt
[Collection("e2e")]
public sealed class TypedLineTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-typed-line-").FullName;
    private readonly string _cwd;
    private readonly TextReader _origIn = Console.In;
    private readonly TextWriter _origOut = Console.Out;

    public TypedLineTests()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        _cwd = Directory.CreateDirectory(Path.Combine(_home, "project")).FullName;
    }

    public void Dispose()
    {
        Console.SetIn(_origIn);
        Console.SetOut(_origOut);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_home, recursive: true); }
        catch (Exception) { }   //a test that failed mid-run may still hold the folder for a moment
    }

    private static ToolRegistry Remembers()
    {
        var tools = new ToolRegistry();
        tools.Register(new StubTool("memory_write"));   //remember dispatches only in a seat that arms the tool it names
        return tools;
    }

    [Theory]
    [InlineData("/init")]
    [InlineData("/remember the slots poll")]
    public async Task THE_RICH_FACE_KEEPS_THE_LINE_BESIDE_THE_PROMPT_IT_SENT(string typed)
    {
        var h = new RichReplHarness(_cwd, tools: Remembers());
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));
        h.Keys.Line(typed);
        h.Keys.Line("/quit");
        await h.RunAsync();

        Holds(typed, h.Convo.Messages.Single(m => m.Role == "user"), h.Client.Requests.Single());
    }

    [Theory]
    [InlineData("/init")]
    [InlineData("/remember the slots poll")]
    public void THE_PLAIN_FACE_KEEPS_THE_LINE_BESIDE_THE_PROMPT_IT_SENT(string typed)
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));
        var convo = new Conversation("sys");
        var repl = new Gatto.Repl.Repl(
            new AgentLoop(client, Remembers(), new HookBus(), new TestToolContext(_cwd), "m"), convo, "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"));
        Console.SetOut(new StringWriter());
        Console.SetIn(new StringReader(typed + "\n/quit\n"));
        repl.RunAsync(CancellationToken.None).GetAwaiter().GetResult();

        Holds(typed, convo.Messages.Single(m => m.Role == "user"), client.Requests.Single());
    }

    //the model reads the prompt, on the wire and after a compaction inside the turn, since the prompt is in no file it could read again
    private static void Holds(string typed, ChatMessage record, ChatRequest sent)
    {
        Assert.Equal(typed, record.Typed);
        Assert.NotEqual(typed, record.Content);
        Assert.Equal(record.Content, sent.Messages.Single(m => m.Role == "user").Content);
        Assert.Equal(record.Content, AgentLoop.PromptOf(record));
    }

    [Fact]
    public void A_TYPED_MESSAGE_WRITES_NO_FIELD_AND_A_COMMANDS_LINE_ROUND_TRIPS()
    {
        var convo = new Conversation("sys");
        using var doc = JsonDocument.Parse(SessionStore.ChatJson(convo.UserRecord(InitPrompt.Text, typed: "/init")));

        Assert.Equal("/init", SessionStore.ParseChatElement(doc.RootElement).Typed);
        Assert.DoesNotContain("\"typed\"", SessionStore.ChatJson(convo.UserRecord("hello")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/init")]
    [InlineData("/remember foo")]
    public void A_REBUILT_SESSION_DRAWS_THE_LINE_ON_BOTH_FACES(string typed)
    {
        const string Prompt = "PLANTED PROMPT 7c2e";
        var theme = new Theme(new TermCaps(true, true));
        var convo = new Conversation("sys");
        convo.Load([convo.UserRecord(Prompt, typed: typed)]);
        convo.AddAssistant("an answer");

        var (_, rebuilt) = TranscriptStore.Rebuild(TranscriptStore.BuildLines(new TranscriptModel("generalist"), convo), theme, "generalist", GlyphSet.Unicode);
        var rows = rebuilt.Items.SelectMany(i => i.Render(100, theme, glyphs: GlyphSet.Unicode)).Select(TermText.StripAnsiForWidth).ToList();
        Assert.Contains(rows, r => r.Contains(typed, StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Contains(Prompt, StringComparison.Ordinal));

        var echoed = new List<string>();
        Console.SetOut(new StringWriter());
        Gatto.Repl.Repl.ReplayTranscript(convo.Messages, new PlainRenderer(), echoed.Add, _ => { });
        Assert.Equal([typed], echoed);
    }

    //a compaction at rest puts the last exchange in the instructions, where the line alone would leave the model without its task
    [Fact]
    public void THE_LAST_EXCHANGE_KEEPS_THE_PROMPT()
    {
        var convo = new Conversation("sys");
        convo.Load([convo.UserRecord("the whole prompt", typed: "/init")]);
        convo.AddAssistant("What must the program do?");

        Assert.Equal(("the whole prompt", "What must the program do?"), Gatto.Repl.Repl.LastTextExchange(convo));
    }

    //the label a compaction hands to the summary hook is what the user typed, never the head of a prompt
    [Fact]
    public void THE_GIST_OF_A_SESSION_THAT_OPENS_WITH_A_COMMAND_IS_ITS_LINE()
    {
        var client = new FakeChatClient();
        client.EnqueueTurn(new StreamEvent.TextDelta("ok"), new StreamEvent.Finished("stop", null));
        client.EnqueueTurn(new StreamEvent.TextDelta("## Goal\nset the project up\n\n## Immediate next step\nwrite the file"), new StreamEvent.Finished("stop", null));
        var gists = new List<string>();
        var hooks = new HookBus();
        hooks.On(HookEvent.SessionSummary, p => { gists.Add(p.Summary!.Gist); return Task.CompletedTask; });
        var repl = new Gatto.Repl.Repl(
            new AgentLoop(client, Remembers(), hooks, new TestToolContext(_cwd), "m"), new Conversation("sys"), "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"), hooks: hooks);
        Console.SetOut(new StringWriter());
        Console.SetIn(new StringReader("/init\n/compact\n/quit\n"));
        repl.RunAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(["/init"], gists);
    }
}
