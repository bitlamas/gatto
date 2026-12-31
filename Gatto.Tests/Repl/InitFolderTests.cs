using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//init makes the memory and mailbox folders and the ignore file before its turn, on both faces, and keeps what is already there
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

    //every path under a folder, files and folders alike, so a folder nobody asked for fails the test
    private static string[] Under(string folder) =>
        Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p)).Order(StringComparer.Ordinal).ToArray();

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

    private static bool Sent(FakeChatClient client, string text) =>
        client.Requests.Any(r => r.Messages.Any(m => m.Role == "user" && m.Content == text));

    private static bool SentInit(FakeChatClient client) => Sent(client, Gatto.Repl.Prompts.InitPrompt.Empty);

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
        Assert.Equal([".gitignore", "mailbox", "memory"], Under(Path.Combine(_cwd, ".gatto")));
        Assert.True(SentInit(client));
    }

    //the program decides, so a folder with one script gets the project's text whatever the model would make of it
    [Fact]
    public void ONE_SCRIPT_IN_THE_FOLDER_SENDS_THE_TEXT_FOR_A_PROJECT()
    {
        File.WriteAllText(Path.Combine(_cwd, "tally.py"), "print(1)\n");

        var client = Plain("/init\n/quit\n");

        Assert.True(Sent(client, Gatto.Repl.Prompts.InitPrompt.Text));
        Assert.False(SentInit(client));
    }

    //a trailing slash is an empty folder, and text after a bar is the file's content
    [Theory]
    [InlineData(true)]
    [InlineData(true, ".git/HEAD|ref: x", ".gitignore|bin/", ".gitattributes|* text", "LICENSE|MIT", "COPYING.txt|GPL", "GATTO.md|# GATTO.md")]
    [InlineData(true, ".git|gitdir: elsewhere", ".gatto/memory/a.md|a fact", "desktop.ini|[x]")]
    [InlineData(true, "README.md|# tally\n\n", "src/", "docs/drafts/")]
    [InlineData(true, "readme.txt|")]
    [InlineData(true, ".vscode/settings.json|{}")]
    [InlineData(true, ".idea/workspace.xml|<x/>")]
    [InlineData(false, ".claude/settings.json|{}")]
    [InlineData(false, ".cursor/rules/a.mdc|a rule")]
    [InlineData(false, "README.md|# tally\n\nCounts words.\n")]
    [InlineData(false, "README.md|Counts words.\n")]
    [InlineData(false, "tally.py|print(1)")]
    [InlineData(false, "note.txt|")]
    [InlineData(false, ".env|KEY=")]
    [InlineData(false, "src/deep/a.cs|class A;")]
    [InlineData(false, ".github/workflows/ci.yml|on: push")]
    [InlineData(false, "licenses.csv|a,b")]
    public void A_FOLDER_IS_EMPTY_WHEN_NOTHING_IN_IT_SAYS_WHAT_THE_PROJECT_IS(bool empty, params string[] entries)
    {
        foreach (var entry in entries)
        {
            var bar = entry.IndexOf('|');
            var path = Path.Combine(_cwd, (bar < 0 ? entry : entry[..bar]).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(bar < 0 ? path : Path.GetDirectoryName(path)!);
            if (bar >= 0) File.WriteAllText(path, entry[(bar + 1)..]);
        }

        Assert.Equal(empty, Gatto.Repl.Prompts.InitPrompt.HoldsNoProject(_cwd));
    }

    //the link leads back up, so a walk that entered it would not end
    [Fact]
    public void A_LINKED_FOLDER_BELOW_COUNTS_AND_IS_NOT_ENTERED()
    {
        var src = Directory.CreateDirectory(Path.Combine(_cwd, "src")).FullName;
        Assert.True(Gatto.Repl.Prompts.InitPrompt.HoldsNoProject(_cwd));

        var link = Links.Junction(Path.Combine(src, "up"), _cwd);

        try { Assert.False(Gatto.Repl.Prompts.InitPrompt.HoldsNoProject(_cwd)); }
        finally { Directory.Delete(link); }
    }

    [FileLinkFact]
    public void A_LINKED_FILE_BELOW_COUNTS()
    {
        var src = Directory.CreateDirectory(Path.Combine(_cwd, "src")).FullName;
        Links.FileLink(Path.Combine(src, "main.py"), Path.Combine(_cwd, "gone.py"));

        Assert.False(Gatto.Repl.Prompts.InitPrompt.HoldsNoProject(_cwd));
    }

    [Fact]
    public void A_FOLDER_THAT_CANNOT_BE_READ_COUNTS_AS_A_PROJECT() =>
        Assert.False(Gatto.Repl.Prompts.InitPrompt.HoldsNoProject(Path.Combine(_cwd, "gone")));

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
    public void FACTS_AND_LETTERS_ALREADY_THERE_ARE_KEPT()
    {
        var fact = Path.Combine(_cwd, ".gatto", "memory", "a-fact.md");
        var letter = Path.Combine(_cwd, ".gatto", "mailbox", "gatto", "m", "generalist", "a.md");
        foreach (var file in new[] { fact, letter })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "kept\n");
        }

        Plain("/init\n/quit\n");

        Assert.Equal("kept\n", File.ReadAllText(fact));
        Assert.Equal("kept\n", File.ReadAllText(letter));
    }

    [Fact]
    public void A_FILE_IN_ONE_FOLDERS_PLACE_LEAVES_THE_OTHER_AND_THE_IGNORE_FILE()
    {
        Directory.CreateDirectory(Path.Combine(_cwd, ".gatto"));
        File.WriteAllText(Path.Combine(_cwd, ".gatto", "memory"), "a file in the folder's place");

        Assert.True(SentInit(Plain("/init\n/quit\n")));

        Assert.True(Directory.Exists(Path.Combine(_cwd, ".gatto", "mailbox")));
        Assert.Equal(Gatto.Core.Home.GattoFolder.ProjectIgnore, File.ReadAllText(Ignore));
    }

    //a launch folder whose own gatto folder is a home keeps its memory and mail in the profile, a mailbox beside gatto.json is read by nothing
    [Fact]
    public void IN_A_FOLDER_THAT_HOLDS_A_HOME_THE_FOLDERS_GO_UNDER_THE_PROFILE()
    {
        var home = Path.Combine(_cwd, ".gatto");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "gatto.json"), "{}");
        var before = Environment.GetEnvironmentVariable("GATTO_HOME");
        Environment.SetEnvironmentVariable("GATTO_HOME", home);
        try { Plain("/init\n/quit\n"); }
        finally { Environment.SetEnvironmentVariable("GATTO_HOME", before); }

        Assert.Equal([".gitignore", "mailbox", "memory"], Under(Path.Combine(home, "profile")));
        Assert.Equal(Gatto.Core.Home.GattoFolder.ProfileIgnore, File.ReadAllText(Path.Combine(home, "profile", ".gitignore")));
        Assert.False(Directory.Exists(Path.Combine(home, "mailbox")));
        Assert.False(Directory.Exists(Path.Combine(home, "memory")));
    }

    [Fact]
    public async Task THE_RICH_FACE_WRITES_THE_IGNORE_FILE_BEFORE_ITS_TURN()
    {
        var h = new RichReplHarness(_cwd, width: 400);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("surveyed"), new StreamEvent.Finished("stop", null));
        h.Keys.Line("/init");
        await h.RunUntilAsync(() => h.Saw("surveyed"));

        Assert.True(SentInit(h.Client));

        Assert.Equal(Gatto.Core.Home.GattoFolder.ProjectIgnore, File.ReadAllText(Ignore));
        Assert.Equal([".gitignore", "mailbox", "memory"], Under(Path.Combine(_cwd, ".gatto")));
    }
}
