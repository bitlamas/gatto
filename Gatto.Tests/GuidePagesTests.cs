using System.Text.RegularExpressions;
using Gatto.Core.Home;

namespace Gatto.Tests;

//the manual's pages: that they hold together, and that a home always has the ones this program came with
public sealed class GuidePagesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-guide-").FullName;
    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string Page(string name) => Path.Combine(_home, "guide", name);

    private static readonly Dictionary<string, string> Two = new(StringComparer.Ordinal) { ["index.md"] = "- one.md: what?\n", ["one.md"] = "one\n" };

    private static readonly Regex Named = new(@"(?<=\()[a-z0-9-]+\.md(?=\))");   //a link is written as the page's name in brackets

    [Fact]
    public void THE_INDEX_NAMES_EXACTLY_THE_PAGES_THAT_SHIP()
    {
        var listed = Regex.Matches(GuidePages.Pages["index.md"], @"(?m)^- ([a-z0-9-]+\.md): ").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(listed.Count, listed.Distinct().Count());
        Assert.Equal(GuidePages.Pages.Keys.Where(k => k != "index.md").Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_PAGE_SENDS_THE_READER_ONLY_TO_PAGES_THAT_SHIP()
    {
        var lost = GuidePages.Pages.SelectMany(p => Named.Matches(p.Value).Where(m => !GuidePages.Pages.ContainsKey(m.Value)).Select(m => $"{p.Key} names {m.Value}"));

        Assert.Empty(lost);
        Assert.True(GuidePages.Pages.Count(p => p.Key != "index.md" && Named.IsMatch(p.Value)) > 20);   //the pattern finds the links there are
    }

    [Fact]
    public void A_PAGE_HOLDS_NO_BOM_AND_NO_CR()
    {
        foreach (var (name, text) in GuidePages.Pages)
        {
            Assert.False(text.StartsWith((char)0xFEFF), $"{name} carries a BOM");
            Assert.False(text.Contains('\r'), $"{name} holds a CR");
        }
    }

    [Fact]
    public void THE_REAL_PAGES_ARE_WRITTEN_AND_A_SECOND_LAUNCH_WRITES_NOTHING()
    {
        GuidePages.EnsureWritten(_home);
        Assert.Equal(GuidePages.Pages.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(Path.Combine(_home, "guide"), "*.md").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        var old = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        foreach (var f in Directory.GetFiles(Path.Combine(_home, "guide"))) File.SetLastWriteTimeUtc(f, old);

        GuidePages.EnsureWritten(_home);

        Assert.All(Directory.GetFiles(Path.Combine(_home, "guide")), f => Assert.Equal(old, File.GetLastWriteTimeUtc(f)));
    }

    [Fact]
    public void ANOTHER_PROGRAM_WRITES_ITS_OWN_PAGES_AND_THE_ONE_IT_NO_LONGER_HAS_GOES()
    {
        GuidePages.EnsureWritten(_home, Two, "a");
        File.WriteAllText(Page("mine.md"), "the user's");

        GuidePages.EnsureWritten(_home, new Dictionary<string, string> { ["index.md"] = "- two.md: what?\n", ["two.md"] = "two\n" }, "b");

        Assert.Equal(["index.md", "mine.md", "two.md"], Directory.GetFiles(Path.Combine(_home, "guide"), "*.md").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.Equal("- two.md: what?\n", File.ReadAllText(Page("index.md")));
        Assert.Equal("the user's", File.ReadAllText(Page("mine.md")));
    }

    [Fact]
    public void A_DELETED_PAGE_AND_A_CUT_ONE_COME_BACK()
    {
        GuidePages.EnsureWritten(_home, Two, "a");
        File.Delete(Page("one.md"));
        GuidePages.EnsureWritten(_home, Two, "a");
        Assert.Equal("one\n", File.ReadAllText(Page("one.md")));

        File.WriteAllText(Page("index.md"), "- one");
        GuidePages.EnsureWritten(_home, Two, "a");
        Assert.Equal(Two["index.md"], File.ReadAllText(Page("index.md")));
    }

    [Fact]
    public void A_RECORD_CUT_SHORT_BRINGS_EVERY_PAGE_BACK()
    {
        GuidePages.EnsureWritten(_home, Two, "a");
        File.WriteAllLines(Page(".written"), File.ReadAllLines(Page(".written")).Take(3));
        File.Delete(Page("one.md"));

        GuidePages.EnsureWritten(_home, Two, "a");

        Assert.True(File.Exists(Page("one.md")));
    }

    //the record is a file anyone can edit, so a row in it never reaches a file that is not a page beside it
    [Fact]
    public void A_RECORD_THAT_NAMES_ANOTHER_FILE_DELETES_NOTHING()
    {
        GuidePages.EnsureWritten(_home, Two, "a");
        var outside = Path.Combine(_home, "keep.md");
        File.WriteAllText(outside, "x");
        File.WriteAllText(Page("notes.txt"), "x");
        File.AppendAllText(Page(".written"), $"1 {Path.Combine("..", "keep.md")}\n1 {outside}\n1 notes.txt\n");

        GuidePages.EnsureWritten(_home, Two, "b");

        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(Page("notes.txt")));
    }

    [Fact]
    public void A_COPIED_HOME_REWRITES_ITS_PAGES_FOR_ITSELF()
    {
        var pages = new Dictionary<string, string> { ["index.md"] = "- one.md: x\n", ["one.md"] = @"the file is ~\.gatto\gatto.json." };
        GuidePages.EnsureWritten(_home, pages, "a");
        var first = File.ReadAllText(Page("one.md"));
        Assert.Equal($"the file is {Path.Combine(GattoHome.Spelled(_home), "gatto.json")}.", first);
        var second = Path.Combine(_home, "second");
        Directory.CreateDirectory(Path.Combine(second, "guide"));
        foreach (var f in Directory.GetFiles(Path.Combine(_home, "guide"))) File.Copy(f, Path.Combine(second, "guide", Path.GetFileName(f)));
        Assert.Equal(GattoHome.Spelled(_home), GuidePages.WrittenFor(second));

        GuidePages.EnsureWritten(second, pages, "a");

        Assert.Equal($"the file is {Path.Combine(GattoHome.Spelled(second), "gatto.json")}.", File.ReadAllText(Path.Combine(second, "guide", "one.md")));
        Assert.Equal(GattoHome.Spelled(second), GuidePages.WrittenFor(second));
    }

    [Theory]
    [InlineData(@"open ~\.gatto\gatto.json", "open @|gatto.json")]
    [InlineData(@"in ~\.gatto\models\<model>\profile.json, and", "in @|models|<model>|profile.json, and")]
    [InlineData(@"the folder ~\.gatto\.", "the folder @|.")]
    [InlineData(@"the folder ~\.gatto.", "the folder @.")]
    [InlineData(@"`~\.gatto\extensions\*.json`", "`@|extensions|*.json`")]
    [InlineData(@"~\.gatto-b\x and ~\.gatto.json and .gatto\x", @"~\.gatto-b\x and ~\.gatto.json and .gatto\x")]
    public void A_PAGE_NAMES_THE_HOME_IT_IS_IN(string text, string becomes) =>
        Assert.Equal(becomes.Replace("@", @"D:\new\tools").Replace('|', Path.DirectorySeparatorChar), GuidePages.Worded(text, @"D:\new\tools"));

    [Theory]
    [InlineData("in A.", "in B.")]
    [InlineData("A", "B")]
    [InlineData("A/x A-b A_c A2 A.json A. A", "B/x A-b A_c A2 A.json B. B")]
    [InlineData("nothing", "nothing")]
    [InlineData("", "")]
    public void A_NAME_IS_PUT_IN_ONLY_WHERE_THE_WHOLE_NAME_STANDS(string text, string becomes) => Assert.Equal(becomes, GattoHome.Renamed(text, "A", "B"));

    //a tool opens the spelled path from the user's folder, so a folder that differs in case is another folder where the disk says so
    [Theory]
    [InlineData("/home/user/.gatto", "/home/user", "~/.gatto", "~/.gatto")]
    [InlineData("/Home/user/.gatto", "/home/user", "~/.gatto", "/Home/user/.gatto")]
    [InlineData("/tmp/gatto", "/", "/tmp/gatto", "/tmp/gatto")]
    public void A_PATH_IS_SHORTENED_BY_THE_RULE_OF_ITS_READER(string path, string profile, string shown, string opened)
    {
        Assert.Equal(shown, GattoHome.UnderProfile(path, profile));
        Assert.Equal(opened, GattoHome.UnderProfile(path, profile, StringComparison.Ordinal));
    }

    [WindowsTheory]
    [InlineData(@"C:\Users\you\.gatto", @"~\.gatto")]
    [InlineData(@"C:\Users\you\.gatto\", @"~\.gatto")]
    [InlineData(@"C:\Users\you\sub\..\.gatto-b", @"~\.gatto-b")]
    [InlineData(@"C:\Users\you2\.gatto", @"C:\Users\you2\.gatto")]
    [InlineData(@"D:\new\tools", @"D:\new\tools")]
    public void A_HOME_IS_SPELLED_FROM_THE_USERS_FOLDER_WHEN_IT_IS_IN_IT(string home, string spelled) =>
        Assert.Equal(spelled, GattoHome.Spelled(home, @"C:\Users\you"));
}
