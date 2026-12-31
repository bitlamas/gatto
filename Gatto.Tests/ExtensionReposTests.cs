using System.Security.Cryptography;
using System.Text;
using Gatto.Cli;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Repos;
using Gatto.Core.Tools;
using Gatto.Extensions;

namespace Gatto.Tests;

//the repositories key, the install record, the origin they give and the three repo verbs, on a home in a temporary folder and a fetch that never leaves the test
public sealed class ExtensionReposTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-repos-").FullName;
    private string Config => Path.Combine(_home, "gatto.json");
    private string Dir => Path.Combine(_home, "extensions");

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private const string Endpoint = "\"endpoints\":{\"local\":{\"base_url\":\"http://127.0.0.1:9\"}},\"default_endpoint\":\"local\"";

    private void WriteConfig(string extra = "") => File.WriteAllText(Config, "{" + Endpoint + (extra.Length > 0 ? "," + extra : "") + "}");

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static byte[] Index(params string[] names) => Encoding.UTF8.GetBytes(
        "{\"format\":1,\"extensions\":[" + string.Join(",", names.Select(n =>
            "{\"name\":\"" + n + "\",\"sha256\":\"" + new string('a', 64) + "\",\"api\":10,\"description\":\"d\",\"licence\":\"MIT\"}")) + "]}");

    //a fetch that answers every request with one outcome and counts the requests
    private sealed class Answers(Func<FetchOutcome> answer)
    {
        public List<Uri> Asked { get; } = [];

        public Task<FetchOutcome> Fetch(Uri uri, long cap, CancellationToken ct)
        {
            Asked.Add(uri);
            return Task.FromResult(answer());
        }
    }

    private static Answers Serving(byte[] bytes) => new(() => FetchOutcome.Of(bytes));

    //every file of the home and its bytes, to show a call left it as it was
    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFiles(_home, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(_home, f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    private Task<RepoResult> Add(string typed, Answers a, bool session = false, bool stdin = false) =>
        ExtensionRepos.RepoAdd(_home, typed, a.Fetch, session, stdin, CancellationToken.None);

    private static string[] Words(RepoResult r) => [.. r.Lines.Select(l => l.Raw)];

    [Fact]
    public void THE_KEY_OF_THE_WRONG_TYPE_IS_A_CONFIG_ERROR()
    {
        WriteConfig("\"extensions\":{\"repos\":\"someone/tools\"}");
        var ex = Assert.Throws<GattoConfigException>(() => GattoConfig.Load(_home));
        Assert.Equal("gatto.json has an \"extensions.repos\" with the wrong type, it must be a list of repositories", ex.Message);
    }

    [Theory]
    [InlineData("\"https://github.com/someone/tools\"")]
    [InlineData("\"someone\"")]
    [InlineData("3")]
    public void AN_ENTRY_THAT_IS_NO_SHORT_FORM_IS_A_CONFIG_ERROR(string entry)
    {
        WriteConfig("\"extensions\":{\"repos\":[" + entry + "]}");
        var ex = Assert.Throws<GattoConfigException>(() => GattoConfig.Load(_home));
        Assert.Equal("gatto.json has an \"extensions.repos\" entry that is not <owner>/<repo>: " + entry, ex.Message);
    }

    [Fact]
    public void THE_KEY_LOADS_FOLDED_TO_LOWER_CASE()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"Someone/Tools\",\"other/x\"]}");
        Assert.Equal(["someone/tools", "other/x"], GattoConfig.Load(_home).ExtensionRepos);
    }

    [Fact]
    public void A_PROJECT_FILE_HOLDING_THE_KEY_IS_REFUSED()
    {
        var project = Directory.CreateDirectory(Path.Combine(_home, "a-project")).FullName;
        Support.ProjectFile.Set(project, """{"extensions":{"repos":["someone/tools"]}}""");
        var ex = Assert.Throws<GattoConfigException>(() => ProjectSettings.Read(project, _home, out _));
        Assert.Contains("unknown key", ex.Message);
        Assert.Contains("extensions", ex.Message);
    }

    [Fact]
    public void THE_RECORD_READS_BACK_WHAT_WAS_WRITTEN()
    {
        Assert.Empty(InstalledRecord.Read(_home).Entries!);
        Assert.True(InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", new string('B', 64))));
        Assert.True(InstalledRecord.Write(_home, e => e["ink"] = new Installed("other/x", new string('c', 64))));
        var read = InstalledRecord.Read(_home);
        Assert.Equal(new Installed("someone/tools", new string('b', 64)), read.Of("quill"));
        Assert.Equal(new Installed("other/x", new string('c', 64)), read.Of("ink"));
        Assert.False(File.Exists(Path.Combine(Dir, InstalledRecord.LockName)));
        Assert.Empty(Directory.EnumerateFiles(Dir, "*.tmp"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"format\":2,\"installed\":{}}")]
    [InlineData("{\"format\":1}")]
    [InlineData("{\"format\":1,\"installed\":{\"quill\":{\"repo\":\"someone\",\"sha256\":\"x\"}}}")]
    public void A_RECORD_THAT_DOES_NOT_READ_IS_UNREADABLE_AND_NEVER_OVERWRITTEN(string text)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(InstalledRecord.PathIn(_home), text);
        Assert.True(InstalledRecord.Read(_home).Unreadable);
        Assert.False(InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", new string('a', 64))));
        Assert.Equal(text, File.ReadAllText(InstalledRecord.PathIn(_home)));
        Assert.Equal(".installed.json was not read", InstalledRecord.NotRead);
    }

    private IReadOnlyList<Gatto.Repl.Prompts.ExtensionView> Rows(IReadOnlySet<string>? vetted = null)
    {
        var ledger = new ExtensionLedger();
        var committed = new List<LoadedExtension>();
        foreach (var src in ExtensionDiscovery.Discover(Dir))
        {
            ledger.Seen(src.Name, ExtensionDiscovery.ContentHash(src));
            committed.Add(new(src.Name, src, new StagedRegistrations(Array.Empty<(ITool, bool)>(), Array.Empty<(string, Func<HookPayload, Task>)>(), null)));
        }
        return ExtensionRows.Build(Dir, ledger, new ArmedSources(), committed, _ => [], _ => [], null,
            OriginFacts.At(_home, vetted ?? new HashSet<string>()), new HashSet<string>());
    }

    private string Plant(string name, string text)
    {
        Directory.CreateDirectory(Dir);
        var path = Path.Combine(Dir, name + ".csx");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void THE_ORIGIN_IS_GATTO_THE_REPOSITORY_OR_BLANK()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\"]}");
        var shipped = Plant("shipped", "var s = 1;\n");
        Plant("quill", "var q = 1;\n");
        Plant("mine", "var m = 1;\n");
        InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", Sha("var q = 1;\n")));
        var vetted = new HashSet<string> { ExtensionDiscovery.ContentHash(ExtensionDiscovery.Discover(Dir).Single(s => s.Name == "shipped")) };
        var rows = Rows(vetted);
        Assert.Equal("gatto", rows.Single(r => r.Name == "shipped").Origin);
        Assert.Equal("someone/tools", rows.Single(r => r.Name == "quill").Origin);
        Assert.Null(rows.Single(r => r.Name == "mine").Origin);
        Assert.True(File.Exists(shipped));
    }

    [Fact]
    public void AN_EDITED_FILE_HAS_NO_ORIGIN()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\"]}");
        Plant("quill", "var q = 2;\n");
        InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", Sha("var q = 1;\n")));
        Assert.Null(Assert.Single(Rows()).Origin);
    }

    [Fact]
    public void A_REPOSITORY_NO_LONGER_ADDED_LEAVES_NO_ORIGIN()
    {
        WriteConfig();
        Plant("quill", "var q = 1;\n");
        InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", Sha("var q = 1;\n")));
        Assert.Null(Assert.Single(Rows()).Origin);
    }

    [Fact]
    public void A_RECORD_THAT_DOES_NOT_READ_BLANKS_EVERY_ORIGIN()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\"]}");
        Plant("shipped", "var s = 1;\n");
        File.WriteAllText(InstalledRecord.PathIn(_home), "not json");
        var vetted = new HashSet<string> { ExtensionDiscovery.ContentHash(ExtensionDiscovery.Discover(Dir).Single()) };
        Assert.Null(Assert.Single(Rows(vetted)).Origin);
    }

    [Fact]
    public async Task REPO_ADD_WRITES_THE_KEY_AND_SAYS_THE_COUNT_AND_THE_ACCESS()
    {
        WriteConfig();
        var r = await Add("https://github.com/Someone/Tools", Serving(Index("quill", "ink")));
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["added someone/tools, 2 extensions available", "extensions run inside gatto and share the same access to your system"], Words(r));
        Assert.Equal(["someone/tools"], GattoConfig.Load(_home).ExtensionRepos);
    }

    [Fact]
    public async Task REPO_ADD_OF_AN_INDEX_THAT_OFFERS_NOTHING_SAYS_SO()
    {
        WriteConfig();
        var r = await Add("someone/tools", Serving(Index()));
        Assert.Equal("added someone/tools, offers nothing", r.Lines[0].Raw);
    }

    [Fact]
    public async Task REPO_ADD_NAMES_THE_ENTRIES_NOT_READ()
    {
        WriteConfig();
        var r = await Add("someone/tools", Serving(Index("quill", "Bad")));
        Assert.Equal(["added someone/tools, 1 extension available", "1 entry not read", "Bad  " + RepoIndex.RuleName,
            "extensions run inside gatto and share the same access to your system"], Words(r));
        Assert.Equal(PartKind.Name, r.Lines[2].Parts[0].Kind);
    }

    [Fact]
    public async Task REPO_ADD_ON_A_FRESH_HOME_MAKES_THE_HOME()
    {
        var r = await Add("someone/tools", Serving(Index("quill")));
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["someone/tools"], GattoConfig.Load(_home).ExtensionRepos);
    }

    [Fact]
    public async Task REPO_ADD_OF_ONE_ALREADY_ADDED_FETCHES_NOTHING()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\"]}");
        var a = Serving(Index());
        var r = await Add("SOMEONE/tools", a);
        Assert.Equal(["someone/tools is already added"], Words(r));
        Assert.Empty(a.Asked);
    }

    [Fact]
    public async Task REPO_ADD_OF_ANOTHER_FORM_SAYS_THE_FORM()
    {
        WriteConfig();
        var a = Serving(Index());
        var r = await Add("gitlab.example/someone/tools", a);
        Assert.Equal(RepoOutcome.Usage, r.Outcome);
        Assert.Equal(["an address is read as https://github.com/<owner>/<repo>"], Words(r));
        Assert.Empty(a.Asked);
    }

    [Fact]
    public async Task REPO_ADD_READS_THE_INDEX_FROM_THE_DEFAULT_BRANCH()
    {
        WriteConfig();
        var a = Serving(Index());
        await Add("someone/tools", a);
        Assert.Equal("https://raw.githubusercontent.com/someone/tools/HEAD/index.json", Assert.Single(a.Asked).ToString());
    }

    public static TheoryData<FetchOutcome, string> Failures => new()
    {
        { new FetchOutcome(FetchKind.Status, Status: 404), "someone/tools answered 404" },
        { new FetchOutcome(FetchKind.NoAnswer), "someone/tools did not answer" },
        { new FetchOutcome(FetchKind.TooLarge), "the index of someone/tools is larger than gatto reads" },
        { new FetchOutcome(FetchKind.Redirect, Status: 301, RedirectHost: "elsewhere.example"), "someone/tools answered with a redirect to elsewhere.example, which gatto does not follow" },
        { new FetchOutcome(FetchKind.Redirect, Status: 302), "someone/tools answered with a redirect, which gatto does not follow" },
        { FetchOutcome.Of(Encoding.UTF8.GetBytes("nope")), "index not read: not a valid index" },
        { FetchOutcome.Of(Encoding.UTF8.GetBytes("{\"format\":7,\"extensions\":[]}")), "index not read: format 7, this gatto reads 1" },
        { FetchOutcome.Of(Index([.. Enumerable.Range(0, RepoIndex.MaxEntries + 1).Select(i => "e" + i)])), "index not read: too many entries" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AN_INDEX_THAT_DOES_NOT_READ_ADDS_NOTHING_AND_LEAVES_THE_HOME(FetchOutcome outcome, string row)
    {
        WriteConfig();
        var before = Snapshot();
        var r = await Add("someone/tools", new Answers(() => outcome));
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal([row], Words(r));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task AN_INDEX_THAT_DOES_NOT_READ_LEAVES_AN_EMPTY_HOME_EMPTY()
    {
        await Add("someone/tools", Serving(Encoding.UTF8.GetBytes("nope")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_home));
    }

    [Fact]
    public async Task A_CANCEL_STOPS_THE_ADD_WITH_ITS_ROW()
    {
        WriteConfig();
        var before = Snapshot();
        var r = await ExtensionRepos.RepoAdd(_home, "someone/tools", (_, _, ct) => throw new OperationCanceledException(ct), false, false, CancellationToken.None);
        Assert.Equal(["someone/tools not read, stopped"], Words(r));
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task REPO_ADD_AND_REMOVE_ARE_REFUSED_UNDER_EITHER_FACT(bool session, bool stdin)
    {
        WriteConfig("\"extensions\":{\"repos\":[\"other/x\"]}");
        var before = Snapshot();
        var a = Serving(Index());
        Assert.Equal(RepoOutcome.Refused, (await Add("someone/tools", a, session, stdin)).Outcome);
        Assert.Equal(RepoOutcome.Refused, ExtensionRepos.RepoRemove(_home, "other/x", session, stdin).Outcome);
        Assert.Empty(a.Asked);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void REPO_REMOVE_TAKES_THE_KEY_AND_LEAVES_THE_FILES_AND_THE_RECORD()
    {
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\",\"other/x\"]}");
        var file = Plant("quill", "var q = 1;\n");
        InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", Sha("var q = 1;\n")));
        var record = File.ReadAllText(InstalledRecord.PathIn(_home));
        var r = ExtensionRepos.RepoRemove(_home, "https://github.com/Someone/Tools.git", false, false);
        Assert.Equal(["removed someone/tools"], Words(r));
        Assert.Equal(["other/x"], GattoConfig.Load(_home).ExtensionRepos);
        Assert.Equal("var q = 1;\n", File.ReadAllText(file));
        Assert.Equal(record, File.ReadAllText(InstalledRecord.PathIn(_home)));
    }

    [Fact]
    public void REPO_REMOVE_OF_ONE_NOT_ADDED_SAYS_SO()
    {
        WriteConfig();
        var before = Snapshot();
        var r = ExtensionRepos.RepoRemove(_home, "someone/tools", false, false);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal(["someone/tools is not added"], Words(r));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void REPO_LIST_NAMES_EACH_OR_SAYS_NONE()
    {
        Assert.Equal(["no repository added"], Words(ExtensionRepos.RepoList(_home)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_home));
        WriteConfig("\"extensions\":{\"repos\":[\"someone/tools\",\"other/x\"]}");
        Assert.Equal(["someone/tools", "other/x"], Words(ExtensionRepos.RepoList(_home)));
    }
}
