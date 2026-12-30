using Gatto.Core.Home;
using Gatto.Extensions;
using Gatto.Roles;

namespace Gatto.Tests;

//the guide role as each home gets it, whose text names a folder in that home
public sealed class ShippedGuideTests : IDisposable
{
    private readonly string _top = Directory.CreateTempSubdirectory("gatto-guiderole-").FullName;
    public void Dispose() => Directory.Delete(_top, recursive: true);

    //names whose first letters would be a tab and a new line where one backslash is not written as two
    private string Home(string name) => Path.Combine(_top, "new", name);
    private static string RoleOf(string home) => Path.Combine(home, "roles", "guide.json");
    private static string Index(string home) => Path.Combine(GattoHome.Spelled(home), "guide", "index.md");

    private static void Launch(string home)
    {
        Directory.CreateDirectory(home);
        ShippedExtensions.EnsureHome(home, (area, why) => Assert.Fail($"{area}: {why}"));
    }

    private static string Real(string spelled) => spelled.StartsWith('~') ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + spelled[1..] : spelled;

    [Fact]
    public void THE_GUIDE_READS_AND_NOTHING_ELSE_AND_ITS_TEXT_NAMES_A_FILE_THAT_IS_THERE()
    {
        var home = Home("tools");
        Launch(home);

        var guide = RoleFile.Load(Path.Combine(home, "roles"), "guide");

        Assert.Equal(["read_file", "glob", "grep"], guide.Tools);
        Assert.True(guide.Callable);
        Assert.False(guide.ContextFiles);   //a project's own rules never reach an answer on gatto
        Assert.Contains($"Read {Index(home)} first", guide.Append, StringComparison.Ordinal);
        Assert.Contains($"files in {Path.GetDirectoryName(Index(home))} that fit", guide.Append, StringComparison.Ordinal);   //the index gives bare names, and a project can hold a file of the same name
        Assert.True(File.Exists(Real(Index(home))));
        Assert.DoesNotContain(GattoHome.Written + Path.DirectorySeparatorChar, guide.Append, StringComparison.Ordinal);
        Assert.Empty(ShippedExtensions.StaleShippedPaths(home));
    }

    //the folder most homes are in keeps the shipped bytes, so what the tree holds is what a model reads there
    [Fact]
    public void THE_DEFAULT_HOMES_NAME_IS_THE_ONE_THE_TREE_HOLDS()
    {
        var shipped = ShippedExtensions.Files["roles/guide.json"];

        Assert.Equal(GattoHome.Written, GattoHome.Spelled(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), GattoHome.Written[2..])));
        Assert.Contains(Path.Combine(GattoHome.Written, "guide", "index.md").Replace(@"\", @"\\"), shipped, StringComparison.Ordinal);
    }

    private static void Copied(string first, string second)
    {
        foreach (var f in Directory.GetFiles(first, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(second, Path.GetRelativePath(first, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        Assert.Equal(GattoHome.Spelled(first), GuidePages.WrittenFor(second));
    }

    [Fact]
    public void A_COPIED_HOME_GETS_ITS_OWN_PATH()
    {
        var (first, second) = (Home("tools"), Home("notes"));
        Launch(first);
        Copied(first, second);
        Assert.Equal(["roles/guide.json"], ShippedExtensions.StaleShippedPaths(second));

        Launch(second);

        var text = RoleFile.Load(Path.Combine(second, "roles"), "guide").Append!;
        Assert.Contains(Index(second), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Index(first), text, StringComparison.Ordinal);
    }

    [Fact]
    public void AN_EDITED_GUIDE_STAYS_AS_THE_USER_LEFT_IT_IN_A_COPIED_HOME_TOO()
    {
        var home = Home("tools");
        Launch(home);
        var mine = File.ReadAllText(RoleOf(home)).Replace("short, then", "long, then", StringComparison.Ordinal);
        File.WriteAllText(RoleOf(home), mine);
        Launch(home);
        Assert.Equal(mine, File.ReadAllText(RoleOf(home)));

        Copied(home, Home("notes"));
        Launch(Home("notes"));
        Assert.Equal(mine, File.ReadAllText(RoleOf(Home("notes"))));
    }

    //the pages are for this home at once, and the record keeps the name the role still has, so the launch after can tell it from a user's edit
    [Fact]
    public void A_COPIED_ROLE_THAT_CANNOT_BE_WRITTEN_YET_IS_WRITTEN_AT_A_LATER_LAUNCH()
    {
        var (first, second) = (Home("tools"), Home("notes"));
        Launch(first);
        Copied(first, second);
        var failed = new List<string>();
        using (new FileStream(RoleOf(second), FileMode.Open, FileAccess.Read, FileShare.Read))
            ShippedExtensions.EnsureHome(second, (area, _) => failed.Add(area));

        Assert.Equal(["extension"], failed);
        Assert.Equal(GattoHome.Spelled(first), GuidePages.WrittenFor(second));
        Assert.Contains(GattoHome.Spelled(second), File.ReadAllText(Path.Combine(second, "guide", "change-a-setting.md")), StringComparison.Ordinal);

        Launch(second);

        Assert.Contains($"Read {Index(second)} first", RoleFile.Load(Path.Combine(second, "roles"), "guide").Append, StringComparison.Ordinal);
        Assert.Equal(GattoHome.Spelled(second), GuidePages.WrittenFor(second));
    }

    //another launch can hold the record while this one writes its roles and extensions, which do not wait for it
    [Fact]
    public void A_RECORD_IN_USE_STOPS_NO_OTHER_FILE()
    {
        var home = Home("tools");
        Launch(home);
        Directory.Delete(Path.Combine(home, "extensions"), recursive: true);
        File.Delete(Path.Combine(home, ".shipped"));
        using (new FileStream(Path.Combine(home, "guide", ".written"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ShippedExtensions.EnsureWritten(home);
            Assert.Empty(ShippedExtensions.StaleShippedPaths(home));
        }
        Assert.True(File.Exists(Path.Combine(home, "extensions", "web_search.csx")));
    }

    //the hash of an old revision is taken of the shipped words, so a home of any name is known and brought up to date
    [Fact]
    public void AN_OLD_GUIDE_IN_ANOTHER_HOME_IS_REPLACED()
    {
        var home = Home("tools");
        var name = Path.Combine(GattoHome.Written, "guide").Replace(@"\", @"\\");
        string old = "{ \"append\": \"old, in " + name + ".\" }\n", now = "{ \"append\": \"new, in " + name + ".\" }\n";
        var files = new Dictionary<string, string> { ["roles/guide.json"] = old };
        ShippedExtensions.EnsureWritten(home, files, new HashSet<string>());
        Assert.Contains("old, in " + Path.Combine(GattoHome.Spelled(home), "guide") + ".", RoleFile.Load(Path.Combine(home, "roles"), "guide").Append, StringComparison.Ordinal);

        files["roles/guide.json"] = now;
        var known = new HashSet<string> { ShippedExtensions.VettedHashFor("roles/guide.json", old) };
        Assert.Equal(["roles/guide.json"], ShippedExtensions.StaleShippedPaths(home, files, known));
        ShippedExtensions.EnsureWritten(home, files, known);

        Assert.Equal("new, in " + Path.Combine(GattoHome.Spelled(home), "guide") + ".", RoleFile.Load(Path.Combine(home, "roles"), "guide").Append);
    }
}
