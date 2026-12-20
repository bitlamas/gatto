using Gatto.Core.Home;

namespace Gatto.Tests;

//whose folder a path is in, where a launch keeps its data, and the ignore file, on real folders and with every home handed in
public sealed class GattoFolderTests : IDisposable
{
    private readonly string _top = Directory.CreateTempSubdirectory("gatto-folder-").FullName;

    public void Dispose() => Links.Remove(_top);

    private string Dir(params string[] parts)
    {
        var path = Path.Combine([_top, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    //a folder named .gatto with a gatto.json in it, the shape of a home
    private string Home(params string[] parts)
    {
        var home = Dir([.. parts, ".gatto"]);
        File.WriteAllText(Path.Combine(home, "gatto.json"), "{}");
        return home;
    }

    private static void Is(FolderOwner kind, string? folder, OwnerOf answer)
    {
        Assert.Equal(kind, answer.Kind);
        Assert.Equal(folder, answer.Folder);
    }

    [Fact]
    public void A_PROJECTS_FOLDER_IS_ANSWERED_FROM_A_PATH_INSIDE_IT()
    {
        var gatto = Dir("proj", ".gatto", "mailbox", "gatto", "m", "r");
        var folder = Path.Combine(_top, "proj", ".gatto");

        Is(FolderOwner.Project, folder, GattoFolder.Owner(gatto));
        Is(FolderOwner.Project, folder, GattoFolder.Owner(Path.Combine(folder, ".gitignore")));
        Is(FolderOwner.Project, folder, GattoFolder.Owner(Path.Combine(folder, "mailbox", "gatto", "profile", "default")));
    }

    [Fact]
    public void THE_FOLDER_ITSELF_IS_NO_PATH_INSIDE_IT_WITH_OR_WITHOUT_A_SEPARATOR()
    {
        var folder = Dir("proj", ".gatto");

        Is(FolderOwner.None, null, GattoFolder.Owner(folder));
        Is(FolderOwner.None, null, GattoFolder.Owner(folder + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void A_HOME_IS_TOLD_BY_THE_FILE_IT_HOLDS()
    {
        var home = Home("user");
        var second = Home("other");

        Is(FolderOwner.Home, home, GattoFolder.Owner(Path.Combine(home, "sessions", "t.jsonl")));
        Is(FolderOwner.Home, second, GattoFolder.Owner(Path.Combine(second, "x")));
        Is(FolderOwner.Profile, Path.Combine(home, "profile"), GattoFolder.Owner(Path.Combine(home, "profile", "memory", "x.md")));
    }

    [Fact]
    public void A_DIRECTORY_NAMED_GATTO_JSON_MAKES_NO_HOME()
    {
        var folder = Dir("proj", ".gatto");
        Directory.CreateDirectory(Path.Combine(folder, "gatto.json"));

        Is(FolderOwner.Project, folder, GattoFolder.Owner(Path.Combine(folder, "memory", "x.md")));
    }

    [Fact]
    public void A_JUNCTION_NAMED_GATTO_TO_A_HOME_IS_THE_HOME_AND_ANOTHER_NAME_IS_NOTHING()
    {
        var home = Home("real");
        var named = Links.Junction(Path.Combine(Dir("holder"), ".gatto"), home);
        var other = Links.Junction(Path.Combine(Dir("holder2"), "link"), home);

        Assert.Equal(FolderOwner.Home, GattoFolder.Owner(Path.Combine(named, "sessions", "t.jsonl")).Kind);
        Assert.Equal(FolderOwner.None, GattoFolder.Owner(Path.Combine(other, "sessions", "t.jsonl")).Kind);
    }

    [Fact]
    public void A_PROFILE_WHOSE_PARENT_IS_NO_HOME_IS_WALKED_PAST()
    {
        var path = Path.Combine(Dir("plain", "profile", "memory"), "x.md");

        Is(FolderOwner.None, null, GattoFolder.Owner(path));
    }

    [Fact]
    public void A_LAUNCH_KEEPS_ITS_DATA_IN_ITS_FOLDER_OR_THE_HOMES_PROFILE()
    {
        var project = Dir("proj");
        var user = Dir("user");
        Home("user");
        var active = Dir("active-home");

        Assert.Equal(Path.Combine(project, ".gatto"), GattoFolder.DataFor(project, active));
        Assert.Equal(Path.Combine(active, "profile"), GattoFolder.DataFor(user, active));
        Assert.True(Path.IsPathRooted(GattoFolder.DataFor(user, "relative-home")));
    }

    [Fact]
    public void THE_IGNORE_FILE_IS_THE_THREE_LINES_AND_AN_EXISTING_ONE_IS_KEPT()
    {
        var folder = Dir("proj", ".gatto");
        var target = Path.Combine(folder, ".gitignore");

        GattoFolder.EnsureIgnore(Path.Combine(folder, "memory", "x.md"));
        Assert.Equal("*\n!skills/\n!skills/**\n"u8.ToArray(), File.ReadAllBytes(target));

        File.WriteAllText(target, "mine\n");
        GattoFolder.EnsureIgnore(Path.Combine(folder, "memory", "x.md"));
        Assert.Equal("mine\n", File.ReadAllText(target));

        File.WriteAllText(target, "");
        GattoFolder.EnsureIgnore(Path.Combine(folder, "memory", "x.md"));
        Assert.Equal(GattoFolder.ProjectIgnore, File.ReadAllText(target));
    }

    [Fact]
    public void A_PROFILE_GETS_A_STAR_AND_A_HOME_OR_A_LOOSE_FOLDER_GETS_NOTHING()
    {
        var home = Home("user");
        Dir("user", ".gatto", "profile");
        var loose = Dir("loose", "inbox");

        GattoFolder.EnsureIgnore(Path.Combine(home, "profile", "mailbox", "x"));
        GattoFolder.EnsureIgnore(Path.Combine(home, "sessions", "t.jsonl"));
        GattoFolder.EnsureIgnore(Path.Combine(loose, "a.md"));

        Assert.Equal("*\n", File.ReadAllText(Path.Combine(home, "profile", ".gitignore")));
        Assert.False(File.Exists(Path.Combine(home, ".gitignore")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_top, "loose"), ".gitignore", SearchOption.AllDirectories));
    }

    [Fact]
    public void PARALLEL_WRITERS_LEAVE_ONE_FILE_AND_NO_TEMPORARY_ONE()
    {
        var folder = Dir("proj", ".gatto");

        Parallel.For(0, 20, _ => GattoFolder.EnsureIgnore(Path.Combine(folder, "memory", "x.md")));

        Assert.Equal(GattoFolder.ProjectIgnore, File.ReadAllText(Path.Combine(folder, ".gitignore")));
        Assert.Equal([".gitignore"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    //every fact goes through MemoryDir.Write, the tool's and a compaction's alike, so its first one writes the folder's ignore file
    [Fact]
    public void A_FIRST_FACT_WRITES_THE_IGNORE_FILE_AND_A_DELETE_WRITES_NONE()
    {
        var project = Dir("proj");

        Gatto.Core.Memory.MemoryDir.Write(project, "first", "a fact\n");
        Assert.Equal(GattoFolder.ProjectIgnore, File.ReadAllText(Path.Combine(project, ".gatto", ".gitignore")));

        File.Delete(Path.Combine(project, ".gatto", ".gitignore"));
        Gatto.Core.Memory.MemoryDir.Delete(project, "first");
        Assert.False(File.Exists(Path.Combine(project, ".gatto", ".gitignore")));
    }

    [Fact]
    public void AN_EXISTING_IGNORE_FILE_SURVIVES_A_FACT_AN_INBOX_AND_AN_ARCHIVE_MOVE()
    {
        var project = Dir("proj");
        var ignore = Path.Combine(Dir("proj", ".gatto"), ".gitignore");
        File.WriteAllText(ignore, "mine\n");
        var inbox = Path.Combine(project, ".gatto", "mailbox", "gatto", "m", "r");

        Gatto.Core.Memory.MemoryDir.Write(project, "first", "a fact\n");
        Gatto.Repl.Watch.CreateFolder(inbox);
        File.WriteAllText(Path.Combine(inbox, "a.md"), "a letter");
        Gatto.Repl.Archive.Move(Path.Combine(inbox, "a.md"), "gatto/m/r/0123abcd", "0123abcd-0000-0000-0000-000000000000", DateTimeOffset.Now);

        Assert.Equal("mine\n", File.ReadAllText(ignore));
        Assert.Empty(Directory.GetFiles(Path.Combine(project, ".gatto", "mailbox"), ".gitignore", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_FACT_IS_WRITTEN_WHEN_THE_IGNORE_FILE_CANNOT_BE()
    {
        var project = Dir("proj");
        Directory.CreateDirectory(Path.Combine(Dir("proj", ".gatto"), ".gitignore"));

        Gatto.Core.Memory.MemoryDir.Write(project, "first", "a fact\n");

        Assert.Equal("a fact\n", File.ReadAllText(Path.Combine(project, ".gatto", "memory", "first.md")));
    }

    //memory, mail and the ignore file stay out of git, skills stay in. global and system config kept out of the run
    [GitFact]
    public void GIT_IGNORES_ALL_BUT_THE_SKILLS()
    {
        var repo = Dir("repo");
        var empty = Path.Combine(_top, "empty.gitconfig");
        File.WriteAllText(empty, "");
        string Git(params string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.Environment["GIT_CONFIG_GLOBAL"] = empty;
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            using var p = System.Diagnostics.Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return output;
        }
        Git("init", "-q");
        foreach (var file in new[] { @".gatto\memory\x.md", @".gatto\mailbox\a\b.md", @".gatto\skills\deploy\SKILL.md", @".gatto\skills\deploy\run.ps1" }.Select(OsPath.Of))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, file))!);
            File.WriteAllText(Path.Combine(repo, file), "x");
        }
        GattoFolder.EnsureIgnore(Path.Combine(repo, ".gatto", "memory", "x.md"));

        var ignored = Git("check-ignore", ".gatto/memory/x.md", ".gatto/mailbox/a/b.md", ".gatto/.gitignore", ".gatto/skills/deploy/SKILL.md");
        Assert.Equal([".gatto/.gitignore", ".gatto/mailbox/a/b.md", ".gatto/memory/x.md"], ignored.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        Assert.Equal([".gatto/skills/deploy/SKILL.md", ".gatto/skills/deploy/run.ps1"],
            Git("ls-files", "--others", "--exclude-standard").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_DIRECTORY_AT_THE_TARGET_STOPS_NOTHING_AND_LEAVES_NO_TEMPORARY_FILE()
    {
        var folder = Dir("proj", ".gatto");
        Directory.CreateDirectory(Path.Combine(folder, ".gitignore"));

        GattoFolder.EnsureIgnore(Path.Combine(folder, "memory", "x.md"));

        Assert.Empty(Directory.GetFiles(folder));
        Assert.True(Directory.Exists(Path.Combine(folder, ".gitignore")));
    }
}

//git is a program the machine may lack, so a test that runs it is skipped by name where it is not found
public sealed class GitFactAttribute : FactAttribute
{
    public GitFactAttribute()
    {
        if (!OnPath()) Skip = "git is not on PATH";
    }

    private static bool OnPath() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(d => File.Exists(Path.Combine(d, "git.exe")) || File.Exists(Path.Combine(d, "git")));
}
