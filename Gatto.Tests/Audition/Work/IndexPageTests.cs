using System.Text.RegularExpressions;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class IndexPageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-work-index-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Keep(string folder, string json)
    {
        Directory.CreateDirectory(Path.Combine(_root, folder));
        File.WriteAllText(Path.Combine(_root, folder, RunRecord.FileName), json);
    }

    private string Page() => IndexPage.Html(IndexPage.Runs(_root));

    private static string[] Rows(string page) => [.. Regex.Matches(page, "<tr><td>.*?</tr>").Select(m => m.Value)];

    [Fact]
    public void THE_NEWEST_RUN_IS_FIRST_WHATEVER_IT_CAME_TO()
    {
        Keep("a", WorkRecords.Whole().ToJson());
        Keep("b", (WorkRecords.Stopped() with { Model = "dokvil" }).ToJson());
        Keep("c", (WorkRecords.Whole() with { Model = "tambus", Started = WorkRecords.Whole().Started.AddDays(-400), End = RunEnd.ServerDied }).ToJson());
        //later by its clock and earlier by the zone it was read in
        Keep("d", (WorkRecords.Whole() with { Model = "arvel", Started = new DateTimeOffset(2031, 3, 4, 23, 0, 0, TimeSpan.FromHours(9)) }).ToJson());
        var rows = Rows(Page());
        Assert.Equal(["b", "a", "d", "c"], rows.Select(r => Regex.Match(r, "href=\"(.)/report.html\"").Groups[1].Value));
        Assert.Equal("<tr><td>5 March 2031, 09:00</td><td><a href=\"b/report.html\">dokvil</a></td><td>1</td><td>medium</td><td>65,536</td><td>stopped</td></tr>", rows[0]);
        Assert.EndsWith("<td></td></tr>", rows[1], StringComparison.Ordinal);
        Assert.EndsWith("<td>the server stopped</td></tr>", rows[3], StringComparison.Ordinal);
        Assert.DoesNotContain("Not read", Page(), StringComparison.Ordinal);
    }

    //a count beside each model would be the number that stands for it
    [Fact]
    public void NO_ROW_HOLDS_A_COUNT()
    {
        Keep("a", WorkRecords.Whole().ToJson());
        Keep("b", WorkRecords.Stopped().ToJson());
        Assert.DoesNotMatch(@"\bdone\b|\bcut\b|\bfailed\b|\d+ of \d+|%", Regex.Replace(Page(), "<style>.*?</style>", "", RegexOptions.Singleline));
    }

    [Fact]
    public void A_FOLDER_THAT_CANNOT_BE_READ_IS_NAMED_AT_THE_FOOT()
    {
        Keep("a", WorkRecords.Whole().ToJson());
        Keep("torn", "{ \"record\": 1");
        Keep("later", WorkRecords.Whole().ToJson().Replace("\"record\": 1", "\"record\": 2", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(_root, "bare & gone"));
        File.WriteAllText(Path.Combine(_root, "index.html"), "the last list");
        var page = Page();
        Assert.Single(Rows(page));
        Assert.EndsWith("<h2>Not read</h2>\n<ul><li>bare &amp; gone</li>\n<li>later</li>\n<li>torn</li></ul>\n</div></body></html>\n", page, StringComparison.Ordinal);
    }

    [Fact]
    public void A_NAME_IS_ENCODED_AND_ITS_LINK_STILL_OPENS()
    {
        const string folder = "2031-03-04 a#b%20c & 'd'";
        Keep(folder, (WorkRecords.Whole() with { Model = "<script>x</script>", Stamp = WorkRecords.Whole().Stamp with { ThinkingNote = "<i>" } }).ToJson());
        var page = Page();
        Assert.DoesNotContain("<script", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<i>", page, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;x&lt;/script&gt;", page, StringComparison.Ordinal);
        var link = System.Net.WebUtility.HtmlDecode(Regex.Match(page, "href=\"([^\"]*)\"").Groups[1].Value);
        //a browser opens a file address, and a bare path would keep every escape as it stands
        var opened = new Uri(new Uri("file:///" + _root.Replace('\\', '/').TrimStart('/') + "/index.html"), link);
        Assert.Equal(Path.Combine(_root, folder, "report.html"), opened.LocalPath);
        Assert.Equal("", opened.Fragment);
    }

    [Fact]
    public void A_LIST_OF_NO_RUNS_IS_A_PAGE()
    {
        Assert.Empty(Rows(Page()));
        Assert.Contains("<h1>Work auditions</h1>", Page(), StringComparison.Ordinal);
    }
}
