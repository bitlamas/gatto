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

    private (string Text, FakeChatClient Client) Run(string input, Func<IReadOnlyList<ExtensionView>>? listExtensions,
        Gatto.Repl.Commands.ExtensionCommands? commands = null)
    {
        var client = new FakeChatClient();
        var loop = new AgentLoop(client, new ToolRegistry(), new HookBus(), new TestToolContext(_cwd), "m");
        var repl = new Gatto.Repl.Repl(
            loop, new Conversation("sys"), "generalist", "m", null, client, null, null, _cwd,
            () => Composed.Text("sys"), _ => new RoleSwitchResult(false, "", null, null, "unused"), listExtensions: listExtensions,
            extensionCommands: commands);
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

    private static readonly Gatto.Core.Repos.Fetch NoFetch = (_, _, _) => throw new InvalidOperationException("no request belongs to this case");

    [Theory]
    [InlineData("/extensions wobble")]
    [InlineData("/extensions list extra")]
    [InlineData("/extensions repo add")]
    public void A_FORM_THIS_GATTO_LACKS_ANSWERS_THE_USAGE(string line)
    {
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, false), NoFetch);
        var (text, client) = Run(line + "\n/quit\n", () => [], commands);

        Assert.Contains("usage: /extensions [list | add <name> | update <name> | remove <name>]", text);
        Assert.Contains("       /extensions repo [list | add <address> | remove <address>]", text);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void A_REDIRECTED_STDIN_REFUSES_A_VERB_THAT_FETCHES()
    {
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, true), NoFetch);
        var (text, client) = Run("/extensions list\n/extensions repo add someone/tools\n/quit\n", () => [], commands);

        Assert.Contains("/extensions list runs only at a terminal", text);
        Assert.Contains("/extensions repo add runs only at a terminal", text);
        Assert.False(File.Exists(Path.Combine(_cwd, "gatto.json")));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void REPO_LIST_ANSWERS_ON_THE_PLAIN_FACE()
    {
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, true), NoFetch);
        var (text, _) = Run("/extensions repo list\n/quit\n", () => [], commands);

        Assert.Contains("no repository added", text);
    }

    [Fact]
    public void REMOVE_ON_THE_PLAIN_FACE_ASKS_A_NUMBERED_QUESTION_AND_2_REMOVES()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_cwd, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "quill.csx"), "//quill\n");
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, false), NoFetch);

        var (text, client) = Run("/extensions remove quill\n2\n/quit\n", () => [], commands);

        Assert.Contains("extensions" + Path.DirectorySeparatorChar + "quill.csx", text);
        Assert.Contains("remove quill?", text);
        Assert.Contains("  1. keep", text);
        Assert.Contains("  2. remove", text);
        Assert.Contains("removed quill", text);
        Assert.False(File.Exists(Path.Combine(dir, "quill.csx")));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void AN_ANSWER_THAT_IS_NO_OPTION_SAYS_THE_CHOICES_AND_IS_ASKED_AGAIN()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_cwd, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "quill.csx"), "//quill\n");
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, false), NoFetch);

        var (text, _) = Run("/extensions remove quill\nremove\n2\n/quit\n", () => [], commands);

        Assert.Contains("pick 1 or 2", text);
        Assert.Contains("removed quill", text);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    public void ONE_OR_THE_END_OF_INPUT_KEEPS_ON_THE_PLAIN_FACE(string answer)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_cwd, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "quill.csx"), "//quill\n");
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, false), NoFetch);

        var (text, _) = Run("/extensions remove quill\n" + (answer.Length > 0 ? answer + "\n/quit\n" : ""), () => [], commands);

        Assert.Contains("nothing was removed", text);
        Assert.True(File.Exists(Path.Combine(dir, "quill.csx")));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("remove")]
    public void A_VERB_WITH_NO_NAME_ON_THE_PLAIN_FACE_ANSWERS_THE_USAGE(string verb)
    {
        var commands = Gatto.Cli.ExtensionsCommand.Bind(_cwd, new Gatto.Cli.TerminalFacts(false, false), NoFetch);

        var (text, client) = Run("/extensions " + verb + "\n/quit\n", () => [], commands);

        Assert.Contains("usage: /extensions [list | add <name> | update <name> | remove <name>]", text);
        Assert.Empty(client.Requests);
    }
}
