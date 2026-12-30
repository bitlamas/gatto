using System.Security.Cryptography;
using System.Text;
using Gatto.Core.Repos;

namespace Gatto.Tests;

//list over a home in a temporary folder and a fetch that answers by repository, one test per row and per state of the record and the folder
public sealed class ExtensionListTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-list-").FullName;
    private string Dir => Path.Combine(_home, "extensions");
    private const int HostApi = 10;
    private static readonly string Body = "var q = 1;\n";
    private static readonly string BodySha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Body)));
    private static readonly string OtherSha = new('f', 64);

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private void Repos(params string[] repos) => File.WriteAllText(Path.Combine(_home, "gatto.json"),
        "{\"endpoints\":{\"local\":{\"base_url\":\"http://127.0.0.1:9\"}},\"default_endpoint\":\"local\",\"extensions\":{\"repos\":["
        + string.Join(",", repos.Select(r => "\"" + r + "\"")) + "]}}");

    private static string Entry(string name, string? sha = null, int api = 10, string description = "writes notes", string? licence = "MIT") =>
        "{\"name\":\"" + name + "\",\"sha256\":\"" + (sha ?? BodySha) + "\",\"api\":" + api + ",\"description\":\"" + description + "\""
        + (licence is null ? "" : ",\"licence\":\"" + licence + "\"") + "}";

    private static FetchOutcome Index(params string[] entries) =>
        FetchOutcome.Of(Encoding.UTF8.GetBytes("{\"format\":1,\"extensions\":[" + string.Join(",", entries) + "]}"));

    private Task<RepoResult> List(Dictionary<string, Func<FetchOutcome>> byRepo, bool session = false, bool stdin = false, CancellationToken ct = default) =>
        ExtensionRepos.List(_home, (uri, _, _) =>
        {
            var key = string.Concat(uri.Segments[1..3]).TrimEnd('/');
            return Task.FromResult(byRepo[key]());
        }, HostApi, session, stdin, ct);

    private Task<RepoResult> One(FetchOutcome index) => List(new() { ["someone/tools"] = () => index });

    private static string[] Words(RepoResult r) => [.. r.Lines.Select(l => l.Raw.TrimEnd())];

    private void PlantFile(string name, string text = "var q = 1;\n")
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, name + ".csx"), text);
    }

    private void Record(string name, string repo = "someone/tools", string? sha = null) =>
        InstalledRecord.Write(_home, e => e[name] = new Installed(repo, sha ?? BodySha));

    //what the entry's row says of it, the tick's word first
    private static string MarkOf(RepoResult r, string name)
    {
        var e = r.Lines.SelectMany(l => l.Entries).Single(e => e.Name == name);
        return string.Join(", ", new[] { e.Installed ? "installed" : "", e.Marks }.Where(m => m.Length > 0));
    }

    private static string[] Names(RepoResult r) => [.. r.Lines.SelectMany(l => l.Entries).Select(e => e.Name)];

    [Fact]
    public async Task NO_REPOSITORY_SAYS_SO_AND_NAMES_THE_FORM_WITH_A_PLACEHOLDER()
    {
        var r = await List([]);
        Assert.Equal(["no repository added", "repo add <owner>/<repo>"], Words(r));
        Assert.Equal(PartKind.Command, r.Lines[1].Parts[0].Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_home));
    }

    [Fact]
    public async Task AN_OFFERED_EXTENSION_HAS_ITS_NAME_AND_DESCRIPTION_UNDER_ITS_REPOSITORY()
    {
        Repos("someone/tools");
        var r = await One(Index(Entry("quill"), Entry("ink", licence: null, description: "draws")));
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["someone/tools, 0 of 2 installed"], Words(r));
        Assert.Equal([PartKind.Repo, PartKind.Aside], r.Lines[0].Parts.Select(p => p.Kind));
        Assert.Equal([new RepoEntry("ink", "draws", false, ""), new RepoEntry("quill", "writes notes", false, "")], r.Lines[0].Entries);
    }

    [Fact]
    public async Task WHAT_IS_INSTALLED_COMES_FIRST_AND_THE_HEADING_COUNTS_IT()
    {
        Repos("someone/tools");
        PlantFile("quill");
        Record("quill");
        var r = await One(Index(Entry("ink"), Entry("ash"), Entry("quill")));
        Assert.Equal(["someone/tools, 1 of 3 installed"], Words(r));
        Assert.Equal(["quill", "ash", "ink"], Names(r));
    }

    [Fact]
    public async Task TWO_REPOSITORIES_EACH_HAVE_THEIR_HEADING_AND_THEIR_OWN_LIST()
    {
        Repos("someone/tools", "other/x");
        var r = await List(new() { ["someone/tools"] = () => Index(Entry("quill")), ["other/x"] = () => Index(Entry("ink"), Entry("ash")) });
        Assert.Equal(["someone/tools, 0 of 1 installed", "other/x, 0 of 2 installed"], Words(r));
        Assert.Equal([1, 2], r.Lines.Select(l => l.Entries.Count));
    }

    [Fact]
    public async Task AN_INDEX_THAT_OFFERS_NOTHING_HAS_ITS_ROW()
    {
        Repos("someone/tools");
        Assert.Equal(["someone/tools offers nothing"], Words(await One(Index())));
    }

    [Fact]
    public async Task THE_ENTRIES_NOT_READ_ARE_COUNTED_UNDER_THE_REPOSITORY()
    {
        Repos("someone/tools");
        var r = await One(Index(Entry("quill"), Entry("con")));
        Assert.Equal(["someone/tools, 0 of 1 installed", "1 entry not read", "con  " + RepoIndex.RuleDevice], Words(r));
        Assert.Equal(2, r.Lines[^1].Indent);
    }

    [Fact]
    public async Task A_REPOSITORY_THAT_DID_NOT_ANSWER_HAS_ITS_ROW_AND_THE_OTHERS_STILL_LIST()
    {
        Repos("someone/tools", "other/x");
        var r = await List(new() { ["someone/tools"] = () => new FetchOutcome(FetchKind.NoAnswer), ["other/x"] = () => Index(Entry("ink")) });
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal(["someone/tools did not answer", "other/x, 0 of 1 installed"], Words(r));
    }

    [Fact]
    public async Task AN_INDEX_THAT_DOES_NOT_READ_GOES_UNDER_ITS_REPOSITORY()
    {
        Repos("someone/tools");
        var r = await One(FetchOutcome.Of(Encoding.UTF8.GetBytes("{\"format\":2,\"extensions\":[]}")));
        Assert.Equal(["someone/tools", "index not read: format 2, this gatto reads 1"], Words(r));
        Assert.Equal(1, r.Lines[1].Indent);
    }

    [Fact]
    public async Task A_STOP_LEAVES_THE_REPOSITORIES_AFTER_IT_UNREAD()
    {
        Repos("someone/tools", "other/x");
        var asked = 0;
        var r = await ExtensionRepos.List(_home, (_, _, ct) => { asked++; throw new OperationCanceledException(ct); }, HostApi, false, false, default);
        Assert.Equal(["someone/tools not read, stopped"], Words(r));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AN_API_ABOVE_THIS_GATTOS_IS_MARKED_AND_A_LOWER_ONE_IS_NOT()
    {
        Repos("someone/tools");
        var r = await One(Index(Entry("quill", api: 11), Entry("ink", api: 3)));
        Assert.Equal("needs api 11", MarkOf(r, "quill"));
        Assert.Equal("", MarkOf(r, "ink"));
    }

    [Fact]
    public async Task INSTALLED_FROM_THIS_REPOSITORY_WITH_ITS_FILE()
    {
        Repos("someone/tools");
        PlantFile("quill");
        Record("quill");
        Assert.Equal("installed", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task A_RECORD_WITH_NO_FILE_IS_NOT_INSTALLED_AND_NOT_CHANGED()
    {
        Repos("someone/tools");
        Record("quill", sha: OtherSha);
        Assert.Equal("", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task A_RECORD_WITH_A_FOLDER_OF_THAT_NAME_INSTEAD_IS_ON_DISK()
    {
        Repos("someone/tools");
        Directory.CreateDirectory(Path.Combine(Dir, "quill"));
        Record("quill");
        Assert.Equal("on disk", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task AN_EDITED_FILE_IS_STILL_INSTALLED()
    {
        Repos("someone/tools");
        PlantFile("quill", "var q = 2;\n");
        Record("quill");
        Assert.Equal("installed", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task AN_INDEX_PAST_THE_RECORD_IS_CHANGED()
    {
        Repos("someone/tools");
        PlantFile("quill");
        Record("quill");
        Assert.Equal("installed, changed", MarkOf(await One(Index(Entry("quill", sha: OtherSha))), "quill"));
    }

    [Fact]
    public async Task A_RECORD_WHOSE_REPOSITORY_IS_NO_LONGER_ADDED_IS_NOT_LISTED()
    {
        Repos("other/x");
        PlantFile("quill");
        Record("quill");
        var r = await List(new() { ["other/x"] = () => Index(Entry("ink")) });
        Assert.DoesNotContain("quill", Names(r));
    }

    [Fact]
    public async Task AN_ENTRY_GONE_FROM_THE_INDEX_HAS_NO_ROW()
    {
        Repos("someone/tools");
        PlantFile("quill");
        Record("quill");
        Assert.DoesNotContain("quill", Names(await One(Index(Entry("ink")))));
    }

    [Theory]
    [InlineData("quill")]
    [InlineData("QUILL")]
    public async Task A_FILE_WITH_NO_RECORD_IS_ON_DISK_HOWEVER_IT_IS_SPELLED(string onDisk)
    {
        Repos("someone/tools");
        PlantFile(onDisk);
        Assert.Equal("on disk", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task A_RECORD_FROM_ANOTHER_REPOSITORY_IS_ON_DISK()
    {
        Repos("someone/tools");
        PlantFile("quill");
        Record("quill", repo: "other/x");
        Assert.Equal("on disk", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task NO_RECORD_AND_NO_FILE_HAS_NO_MARK()
    {
        Repos("someone/tools");
        Assert.Equal("", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Fact]
    public async Task A_RECORD_THAT_DOES_NOT_READ_LISTS_AS_FILE_WITH_NO_RECORD()
    {
        Repos("someone/tools");
        PlantFile("quill");
        File.WriteAllText(InstalledRecord.PathIn(_home), "not json");
        Assert.Equal("on disk", MarkOf(await One(Index(Entry("quill"))), "quill"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LIST_IS_REFUSED_UNDER_EITHER_FACT_WITH_NO_REQUEST(bool session, bool stdin)
    {
        Repos("someone/tools");
        var asked = 0;
        var r = await List(new() { ["someone/tools"] = () => { asked++; return Index(); } }, session, stdin);
        Assert.Equal(RepoOutcome.Refused, r.Outcome);
        Assert.Equal(0, asked);
    }
}
