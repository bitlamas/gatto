using Gatto.Core.Client;
using Gatto.Core.Memory;
using Gatto.Core.Session;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//a launch from the user's folder, whose .gatto is the home: memory and mail go to the home's profile folder, which archives and stays out of git
[Collection("e2e")]
public sealed class ProfileFolderReplTests : IDisposable
{
    private readonly string _user = Directory.CreateTempSubdirectory("gatto-profile-user-").FullName;
    private readonly string _home;

    public ProfileFolderReplTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_user, ".gatto")).FullName;
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{}");
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        try { Directory.Delete(_user, recursive: true); } catch { }
    }

    private string Profile(params string[] parts) => Path.Combine([_home, "profile", .. parts]);

    [Fact]
    public async Task THE_INBOX_OPENS_IN_THE_PROFILE_AND_A_KEPT_LETTER_IS_ARCHIVED_THERE()
    {
        var store = new SessionStore(_home, _user);
        var h = new RichReplHarness(_user, width: 400, sessions: store);
        h.Client.EnqueueTurn(new StreamEvent.TextDelta("read it"), new StreamEvent.Finished("stop", null));
        var seat = Profile("mailbox", "gatto", "test-model", "default");
        var written = false;
        h.Keys.Line("/inbox");
        await h.RunUntilAsync(() =>
        {
            if (!written && h.Saw("inbox open: "))
            {
                File.WriteAllText(Path.Combine(seat, "a.md"), "the letter");
                written = true;
            }
            return File.Exists(Profile("mailbox", ".archive", "gatto", "test-model", "default", "a.md.read"));
        });

        Assert.Equal(seat, Gatto.Repl.Repl.SeatInboxFor(_user, h.ModelName, "default"));
        Assert.False(File.Exists(Path.Combine(seat, "a.md")));
        Assert.Equal("*\n", File.ReadAllText(Profile(".gitignore")));
        Assert.False(File.Exists(Path.Combine(_home, ".gitignore")));
        Assert.False(Directory.Exists(Path.Combine(_home, "mailbox")));
    }

    [Fact]
    public void A_FACT_LANDS_IN_THE_PROFILE_AND_EVERY_READER_FINDS_IT_THERE()
    {
        MemoryDir.Write(_user, "kept-fact", "a fact kept for the user's folder\n");

        Assert.True(File.Exists(Profile("memory", "kept-fact.md")));
        Assert.Equal(Profile("memory"), MemoryDir.DirFor(_user));
        Assert.Contains("a fact kept for the user's folder", MemoryIndex.Compose(_user, 2000).Text, StringComparison.Ordinal);
        Assert.Equal("*\n", File.ReadAllText(Profile(".gitignore")));
        Assert.False(File.Exists(Path.Combine(_home, ".gitignore")));
        Assert.Contains("prune ", Gatto.Cli.GattoApp.MemoryTruncationWarning(2, _user), StringComparison.Ordinal);
        Assert.Contains(Path.Combine("profile", "memory"), Gatto.Cli.GattoApp.MemoryTruncationWarning(2, _user), StringComparison.Ordinal);
    }

    [Fact]
    public void A_PROJECT_LAUNCH_KEEPS_ITS_WARNING_WORD_FOR_WORD()
    {
        var project = Directory.CreateDirectory(Path.Combine(_user, "proj")).FullName;

        Assert.Equal($"memory index over budget: 4 facts not shown; prune .gatto{Path.DirectorySeparatorChar}memory{Path.DirectorySeparatorChar}",
            Gatto.Cli.GattoApp.MemoryTruncationWarning(4, project));
    }
}
