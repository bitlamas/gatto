using Gatto.Tests.Support;
using System.Security.Cryptography;
using System.Text;
using Gatto.Core.Repos;

namespace Gatto.Tests;

//add, update and remove on a home in a temporary folder, every repository a fake host that never leaves the test
public sealed class ExtensionInstallTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-install-").FullName;
    private string Config => Path.Combine(_home, "gatto.json");
    private string Dir => Path.Combine(_home, "extensions");
    private const int Api = 10;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private const string Endpoint = "\"endpoints\":{\"local\":{\"base_url\":\"http://127.0.0.1:9\"}},\"default_endpoint\":\"local\"";

    private void WriteConfig(params string[] repos) => WriteConfigWith(repos, "");

    private void WriteConfigWith(string[] repos, string extra) =>
        File.WriteAllText(Config, "{" + Endpoint + ",\"extension_repos\":[" + string.Join(",", repos.Select(r => "\"" + r + "\"")) + "]"
            + (extra.Length > 0 ? "," + extra : "") + "}");

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    //a host serving indexes and files by address, counting what was asked, a missing address answering 404
    private sealed class Host
    {
        public Dictionary<string, Func<FetchOutcome>> At { get; } = new(StringComparer.Ordinal);
        public List<Uri> Asked { get; } = [];

        public Task<FetchOutcome> Fetch(Uri uri, long cap, CancellationToken ct)
        {
            Asked.Add(uri);
            return Task.FromResult(At.TryGetValue(uri.ToString(), out var f) ? f() : new FetchOutcome(FetchKind.Status, Status: 404));
        }

        //an index of these files with their true sha256, each file served beside it
        public void Offer(string repo, params (string Name, byte[] Bytes)[] files) => OfferAt(repo, Api, files);

        public void OfferAt(string repo, int api, params (string Name, byte[] Bytes)[] files)
        {
            var entries = files.Select(f => "{\"name\":\"" + f.Name + "\",\"description\":\"d\",\"licence\":\"MIT\",\"api\":" + api
                + ",\"sha256\":\"" + Sha(f.Bytes) + "\"}");
            var index = Encoding.UTF8.GetBytes("{\"format\":1,\"extensions\":[" + string.Join(",", entries) + "]}");
            At[Root(repo) + "index.json"] = () => FetchOutcome.Of(index);
            foreach (var (name, bytes) in files) At[Root(repo) + name + ".csx"] = () => FetchOutcome.Of(bytes);
        }

        public static string Root(string repo) => "https://raw.githubusercontent.com/" + repo + "/HEAD/";
    }

    private static readonly byte[] Quill = Encoding.UTF8.GetBytes("var q = 1;\r\nvar r = 2;\r\n");

    private readonly List<RepoLine> _said = [];

    private Task<RepoResult> Add(string typed, Host host, Func<string, string?>? shipped = null, bool session = false, bool stdin = false) =>
        ExtensionRepos.Add(_home, typed, host.Fetch, shipped ?? (_ => null), Api, session, stdin, _said.Add, CancellationToken.None);

    private static string[] Words(RepoResult r) => [.. r.Lines.Select(l => l.Raw)];

    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFiles(_home, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(_home, f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    private string Plant(string file, string text = "var p = 1;\n")
    {
        Directory.CreateDirectory(Dir);
        var path = Path.Combine(Dir, file);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task ADD_WRITES_THE_BYTES_RECEIVED_RECORDS_THEM_AND_SAYS_INSTALLED()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        var r = await Add("quill", host);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["installed quill, MIT, on at the next launch"], Words(r));
        Assert.Equal(Quill, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.Equal(new Installed("someone/tools", Sha(Quill)), InstalledRecord.Read(_home).Of("quill"));
        Assert.Equal(PartKind.Subject, r.Lines[0].Parts[1].Kind);
        Assert.Equal(PartKind.Licence, r.Lines[0].Parts[3].Kind);
    }

    [Fact]
    public async Task THE_FETCH_ROW_IS_SAID_BEFORE_THE_FILE_IS_ASKED()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        var askedWhenSaid = new List<int>();
        var r = await ExtensionRepos.Add(_home, "quill", host.Fetch, _ => null, Api, false, false,
            l => { askedWhenSaid.Add(host.Asked.Count); _said.Add(l); }, CancellationToken.None);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal([1, 1], askedWhenSaid);
        Assert.Equal(Host.Root("someone/tools") + "quill.csx", _said[0].Raw);
        Assert.Equal(PartKind.Url, _said[0].Parts[0].Kind);
        Assert.Equal(Path.Combine(Dir, "quill.csx"), _said[1].Raw);
        Assert.Equal(PartKind.Destination, _said[1].Parts[0].Kind);
        Assert.Equal(Host.Root("someone/tools") + "quill.csx", host.Asked[1].ToString());
    }

    [Fact]
    public async Task A_MISMATCH_WRITES_NOTHING_AND_LEAVES_NO_TEMPORARY_FILE()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        var other = Encoding.UTF8.GetBytes("var evil = 1;\n");
        host.At[Host.Root("someone/tools") + "quill.csx"] = () => FetchOutcome.Of(other);
        var before = Snapshot();
        var r = await Add("quill", host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal(["quill.csx: sha256 " + Sha(Quill) + ", file " + Sha(other), "the index and the file do not match"], Words(r));
        Assert.Equal(PartKind.Sha, r.Lines[0].Parts[2].Kind);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task THE_SWEEP_TAKES_OLD_LEFTOVERS_AND_LEAVES_THE_RECORD_THE_LOCK_AND_THE_CACHE()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        var old = new[] { Plant(".add-0123abcd.tmp"), Plant(".installed.json.0123456789abcdef0123456789abcdef.tmp") };
        foreach (var f in old) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-11));
        var fresh = Plant(".add-89abcdef.tmp");
        var other = Plant(".notes.tmp");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddMinutes(-11));
        Directory.CreateDirectory(Path.Combine(Dir, ".cache"));
        var dll = Path.Combine(Dir, ".cache", "quill-0123456789ab.dll");
        File.WriteAllText(dll, "x");
        await Add("quill", host);
        Assert.True(File.Exists(other));
        Assert.All(old, f => Assert.False(File.Exists(f)));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(InstalledRecord.PathIn(_home)));
        Assert.True(File.Exists(dll));
    }

    [Theory]
    [InlineData("MyExt.csx", "MyExt.csx")]
    [InlineData("MYEXT", "MYEXT")]
    public async Task A_NAME_ON_DISK_IN_ANY_CASE_IS_REFUSED_BY_THE_DISK_SPELLING(string onDisk, string said)
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("myext", Quill));
        if (onDisk.EndsWith(".csx", StringComparison.Ordinal)) Plant(onDisk);
        else Directory.CreateDirectory(Path.Combine(Dir, onDisk));
        var before = Snapshot();
        var r = await Add("myext", host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal([said + " is already in extensions"], Words(r));
        Assert.Equal(before, Snapshot());
        Assert.DoesNotContain(host.Asked, u => u.ToString().EndsWith(".csx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TWO_REPOSITORIES_OFFERING_ONE_NAME_INSTALL_NOTHING_AND_LIST_BOTH()
    {
        WriteConfig("someone/tools", "other/x");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        host.Offer("other/x", ("quill", Quill));
        var r = await Add("quill", host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal(["no repository offers quill on its own", "someone/tools/quill", "other/x/quill"], Words(r));
        Assert.Equal(PartKind.Qualified, r.Lines[1].Parts[0].Kind);
        Assert.False(Directory.Exists(Dir));
    }

    [Fact]
    public async Task THE_QUALIFIED_FORM_INSTALLS_FROM_ITS_REPOSITORY()
    {
        WriteConfig("someone/tools", "other/x");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Encoding.UTF8.GetBytes("var a = 1;\n")));
        host.Offer("other/x", ("quill", Quill));
        var r = await Add("Other/X/quill", host);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(Quill, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.Equal("other/x", InstalledRecord.Read(_home).Of("quill")!.Repo);
        Assert.DoesNotContain(host.Asked, u => u.ToString().Contains("someone/tools", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_REPOSITORY_THAT_DID_NOT_ANSWER_BLOCKS_THE_PLAIN_NAME_AND_NOT_THE_QUALIFIED_ONE()
    {
        WriteConfig("someone/tools", "other/x");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        host.At[Host.Root("other/x") + "index.json"] = () => new FetchOutcome(FetchKind.NoAnswer);
        var r = await Add("quill", host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal(["other/x did not answer"], Words(r));
        Assert.False(File.Exists(Path.Combine(Dir, "quill.csx")));
        var q = await Add("someone/tools/quill", host);
        Assert.Equal(RepoOutcome.Done, q.Outcome);
    }

    [Fact]
    public async Task NO_REPOSITORY_ADDED_NONE_OFFERING_AND_ONE_NOT_ADDED_ARE_SAID()
    {
        var host = new Host();
        Assert.Equal(["no repository added", "repo add <owner>/<repo>"], Words(await Add("quill", host)));
        WriteConfig("someone/tools");
        host.Offer("someone/tools", ("ink", Quill));
        Assert.Equal(["no repository offers quill"], Words(await Add("quill", host)));
        Assert.Equal(["other/x is not added"], Words(await Add("other/x/quill", host)));
        Assert.Equal(["someone/tools does not offer quill"], Words(await Add("someone/tools/quill", host)));
        Assert.False(File.Exists(Path.Combine(Dir, "quill.csx")));
    }

    [Theory]
    [InlineData("..\\roles")]
    [InlineData("a/b")]
    [InlineData("a/b/c/d")]
    [InlineData("someone/tools/Bad")]
    [InlineData("con")]
    public async Task A_TYPED_NAME_THAT_IS_NO_NAME_FETCHES_NOTHING(string typed)
    {
        WriteConfig("someone/tools");
        var host = new Host();
        var r = await Add(typed, host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal([typed + " is not an extension name"], Words(r));
        Assert.Empty(host.Asked);
    }

    [Fact]
    public async Task AN_ENTRY_ASKING_A_HIGHER_API_INSTALLS_AND_SAYS_SO()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.OfferAt("someone/tools", Api + 1, ("quill", Quill));
        var r = await Add("quill", host);
        Assert.Equal(["installed quill, MIT, on at the next launch", $"quill needs api {Api + 1}, this gatto has {Api}"], Words(r));
    }

    [Fact]
    public async Task A_SHIPPED_NAME_IS_WRITTEN_FROM_THE_BINARY_AND_FETCHES_NOTHING()
    {
        WriteConfigWith([], "\"extensions_off\":[\"bundled\"]");
        var host = new Host();
        string? Shipped(string n) => n == "bundled" ? "var b = 1;\nvar c = 2;\n" : null;
        var r = await Add("bundled", host, Shipped);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["installed bundled, on at the next launch"], Words(r));
        Assert.Equal("var b = 1;\nvar c = 2;\n", File.ReadAllText(Path.Combine(Dir, "bundled.csx")));
        Assert.Empty(host.Asked);
        Assert.Null(InstalledRecord.Read(_home).Of("bundled"));
        Assert.DoesNotContain("bundled", File.ReadAllText(Config));
        Assert.Equal(["bundled.csx is already in extensions"], Words(await Add("bundled", host, Shipped)));
    }

    [Fact]
    public async Task A_RECORD_THAT_FAILS_TO_WRITE_LEAVES_THE_FILE_AND_SAYS_SO()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        Plant(InstalledRecord.FileName, "not json");
        var r = await Add("quill", host);
        Assert.Equal(["installed quill, MIT, on at the next launch", ".installed.json was not written"], Words(r));
        Assert.Equal(Quill, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.Equal("not json", File.ReadAllText(InstalledRecord.PathIn(_home)));
    }

    [Fact]
    public async Task ADD_TAKES_THE_NAME_OUT_OF_EXTENSIONS_OFF_AND_LEAVES_THE_OTHERS()
    {
        WriteConfigWith(["someone/tools"], "\"extensions_off\":[\"ink\",\"quill\"]");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        await Add("quill", host);
        Assert.Contains("\"ink\"", File.ReadAllText(Config));
        Assert.DoesNotContain("\"quill\"", File.ReadAllText(Config));
    }

    [Fact]
    public async Task TWO_ADDS_AT_ONCE_LEAVE_BOTH_RECORDS()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill), ("ink", Encoding.UTF8.GetBytes("var i = 1;\n")));
        var results = await Task.WhenAll(
            Task.Run(() => ExtensionRepos.Add(_home, "quill", host.Fetch, _ => null, Api, false, false, _ => { }, CancellationToken.None)),
            Task.Run(() => ExtensionRepos.Add(_home, "ink", host.Fetch, _ => null, Api, false, false, _ => { }, CancellationToken.None)));
        Assert.All(results, r => Assert.Equal(RepoOutcome.Done, r.Outcome));
        var read = InstalledRecord.Read(_home);
        Assert.NotNull(read.Of("quill"));
        Assert.NotNull(read.Of("ink"));
    }

    private readonly List<string> _asked = [];

    private Task<RepoResult> Update(string name, Host host, bool replace = false, bool session = false, bool stdin = false) =>
        ExtensionRepos.Update(_home, name, host.Fetch, Api, session, stdin, _said.Add, q => { _asked.Add(q); return replace; }, CancellationToken.None);

    private static readonly byte[] Quill2 = Encoding.UTF8.GetBytes("var q = 2;\r\n");

    //a home where quill came from someone/tools at these bytes, with what is on disk now and what the index offers now
    private Host Installed(byte[] recorded, byte[]? onDisk, byte[] offered, string repo = "someone/tools")
    {
        WriteConfig(repo);
        if (onDisk is not null)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(Path.Combine(Dir, "quill.csx"), onDisk);
        }
        InstalledRecord.Write(_home, e => e["quill"] = new Installed(repo, Sha(recorded)));
        var host = new Host();
        host.Offer(repo, ("quill", offered));
        return host;
    }

    [Fact]
    public async Task UPDATE_OF_A_NAME_WITH_NO_RECORD_AND_NO_FILE_IS_NOT_INSTALLED()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        Assert.Equal(["quill is not installed"], Words(await Update("quill", host)));
        Assert.Empty(host.Asked);
    }

    [Fact]
    public async Task UPDATE_OF_A_RECORD_WHOSE_FILE_IS_GONE_DROPS_THE_RECORD()
    {
        var host = Installed(Quill, null, Quill2);
        Assert.Equal(["quill is not installed"], Words(await Update("quill", host)));
        Assert.Null(InstalledRecord.Read(_home).Of("quill"));
        Assert.Empty(host.Asked);
    }

    [Fact]
    public async Task AN_UNCHANGED_FILE_IS_AS_ITS_REPOSITORY_HAS_IT()
    {
        var host = Installed(Quill, Quill, Quill);
        var r = await Update("quill", host);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["quill is as someone/tools has it"], Words(r));
        Assert.Single(host.Asked);
        Assert.Empty(_said);
    }

    [Fact]
    public async Task AN_AUTHORS_CHANGE_REPLACES_THE_FILE_WITH_NO_QUESTION()
    {
        var host = Installed(Quill, Quill, Quill2);
        var r = await Update("quill", host);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["updated quill, available at the next launch"], Words(r));
        Assert.Equal([Host.Root("someone/tools") + "quill.csx", Path.Combine(Dir, "quill.csx"), "installed at " + Sha(Quill), "index has    " + Sha(Quill2)],
            _said.Select(l => l.Raw));
        Assert.All(_said.Skip(2), l => Assert.Equal(PartKind.Sha, l.Parts[1].Kind));
        Assert.Empty(_asked);
        Assert.Equal(Quill2, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.Equal(Sha(Quill2), InstalledRecord.Read(_home).Of("quill")!.Sha256);
        Assert.Empty(Directory.EnumerateFiles(Dir, "*.tmp"));
    }

    [Fact]
    public async Task AN_UPDATE_TO_A_HIGHER_API_SAYS_SO()
    {
        var host = Installed(Quill, Quill, Quill2);
        host.OfferAt("someone/tools", Api + 2, ("quill", Quill2));
        Assert.Equal(["updated quill, available at the next launch", $"quill needs api {Api + 2}, this gatto has {Api}"], Words(await Update("quill", host)));
    }

    [Fact]
    public async Task AN_EDITED_FILE_ASKS_ONCE_AND_KEEP_FETCHES_NOTHING()
    {
        var edited = Encoding.UTF8.GetBytes("var mine = 1;\n");
        var host = Installed(Quill, edited, Quill2);
        var r = await Update("quill", host, replace: false);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["nothing was changed"], Words(r));
        Assert.Equal(["quill.csx was edited. replace it?"], _asked);
        Assert.Equal(4, _said.Count);
        Assert.Single(host.Asked);
        Assert.Equal(edited, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
    }

    [Fact]
    public async Task REPLACE_PUTS_BACK_THE_REPOSITORYS_BYTES_OVER_AN_EDIT()
    {
        var host = Installed(Quill, Encoding.UTF8.GetBytes("var mine = 1;\n"), Quill);
        var r = await Update("quill", host, replace: true);
        Assert.Equal(["updated quill, available at the next launch"], Words(r));
        Assert.Single(_asked);
        Assert.Equal(Quill, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
    }

    [Fact]
    public async Task AN_UPDATE_MISMATCH_LEAVES_THE_OLD_FILE()
    {
        var host = Installed(Quill, Quill, Quill2);
        host.At[Host.Root("someone/tools") + "quill.csx"] = () => FetchOutcome.Of(Encoding.UTF8.GetBytes("var evil = 1;\n"));
        var r = await Update("quill", host);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal("the index and the file do not match", r.Lines[^1].Raw);
        Assert.Equal("quill.csx: sha256 " + Sha(Quill2) + ", file " + Sha(Encoding.UTF8.GetBytes("var evil = 1;\n")), r.Lines[^2].Raw);
        Assert.Equal(2, r.Lines[^2].Parts.Count(p => p.Kind == PartKind.Sha));
        Assert.Equal(Quill, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.Equal(Sha(Quill), InstalledRecord.Read(_home).Of("quill")!.Sha256);
    }

    [Fact]
    public async Task AN_UPDATE_READS_A_RECORD_KEY_IN_ANY_LETTER_CASE()
    {
        WriteConfig("someone/tools");
        Plant("Quill.csx", "var mine = 1;\n");
        Plant(InstalledRecord.FileName, "{\"format\":1,\"installed\":{\"Quill\":{\"repo\":\"someone/tools\",\"sha256\":\"" + Sha(Quill) + "\"}}}");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill2));
        Assert.Equal(["nothing was changed"], Words(await Update("quill", host)));
        Assert.Equal(["quill.csx was edited. replace it?"], _asked);
    }

    [Fact]
    public void A_RECORD_HOLDING_ONE_NAME_IN_TWO_CASES_DOES_NOT_READ()
    {
        var sha = new string('a', 64);
        Plant(InstalledRecord.FileName, "{\"format\":1,\"installed\":{\"Quill\":{\"repo\":\"someone/tools\",\"sha256\":\"" + sha
            + "\"},\"quill\":{\"repo\":\"someone/tools\",\"sha256\":\"" + sha + "\"}}}");
        Assert.True(InstalledRecord.Read(_home).Unreadable);
    }

    [Fact]
    public async Task UPDATE_REFUSES_EACH_ROW_OF_THE_TABLE_IT_CANNOT_UPDATE()
    {
        WriteConfig("someone/tools");
        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(Path.Combine(Dir, "quill.csx"), Quill);
        Assert.Equal(["quill was not installed from a repository"], Words(await Update("quill", new Host())));

        File.Delete(Path.Combine(Dir, "quill.csx"));
        var host = Installed(Quill, null, Quill);
        Directory.CreateDirectory(Path.Combine(Dir, "Quill"));
        Assert.Equal(["Quill is a folder in extensions"], Words(await Update("quill", host)));
        Directory.Delete(Path.Combine(Dir, "Quill"));

        host = Installed(Quill, Quill, Quill);
        WriteConfig("other/x");
        Assert.Equal(["someone/tools is not added"], Words(await Update("quill", host)));

        host = Installed(Quill, Quill, Quill);
        host.Offer("someone/tools", ("ink", Quill));
        Assert.Equal(["someone/tools no longer offers quill"], Words(await Update("quill", host)));

        File.WriteAllText(InstalledRecord.PathIn(_home), "not json");
        Assert.Equal([".installed.json was not read"], Words(await Update("quill", host)));
    }

    [Fact]
    public async Task A_NAME_TWO_REPOSITORIES_OFFER_UPDATES_FROM_ITS_RECORDS_REPOSITORY_ALONE()
    {
        var host = Installed(Quill, Quill, Quill2);
        WriteConfig("other/x", "someone/tools");
        host.Offer("other/x", ("quill", Encoding.UTF8.GetBytes("var other = 1;\n")));
        await Update("quill", host);
        Assert.Equal(Quill2, File.ReadAllBytes(Path.Combine(Dir, "quill.csx")));
        Assert.DoesNotContain(host.Asked, u => u.ToString().Contains("other/x", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UPDATE_IS_REFUSED_UNDER_EITHER_FACT(bool session, bool stdin)
    {
        var host = Installed(Quill, Quill, Quill2);
        var before = Snapshot();
        Assert.Equal(RepoOutcome.Refused, (await Update("quill", host, session: session, stdin: stdin)).Outcome);
        Assert.Empty(host.Asked);
        Assert.Equal(before, Snapshot());
    }

    //a home whose default endpoint is the one a source called cloudy registers, with a local endpoint beside it or not
    private void WriteEndpoints(bool local = true, bool localModel = false)
    {
        var endpoints = (local ? "\"local\":{\"base_url\":\"http://127.0.0.1:9\"}," : "") + "\"far\":{\"base_url\":\"https://far.example\"}";
        File.WriteAllText(Config, "{\"endpoints\":{" + endpoints + "},\"default_endpoint\":\"far\"}");
        if (localModel) Gatto.Core.Home.GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "some-model");
    }

    private static RemoveSession Session(string? serving = null, bool loaded = true, bool tool = false, bool talked = false, string[]? roles = null) =>
        new(serving, n => loaded && n == "cloudy" ? ["far"] : [], _ => tool, talked, e => roles ?? []);

    private (RemovePlan? Plan, RepoResult? Answer) PlanRemove(string typed, RemoveSession? session = null, bool sessionVariable = false, bool stdin = false) =>
        ExtensionRepos.PlanRemove(_home, typed, session, sessionVariable, stdin);

    private static string DefaultEndpoint(string config) =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(config)).RootElement.GetProperty("default_endpoint").GetString()!;

    [Theory]
    [InlineData("..")]
    [InlineData("..\\roles")]
    [InlineData(".cache")]
    [InlineData(".installed")]
    [InlineData("a/b")]
    [InlineData("ghost")]
    public void REMOVE_OF_A_NAME_THAT_IS_NO_SOURCE_ON_DISK_IS_NOT_INSTALLED(string typed)
    {
        WriteConfig();
        Plant("quill.csx");
        Plant(".installed.json", "{\"format\":1,\"installed\":{}}");
        Directory.CreateDirectory(Path.Combine(Dir, ".cache"));
        var before = Snapshot();
        var (plan, answer) = PlanRemove(typed);
        Assert.Null(plan);
        Assert.Equal([typed + " is not installed"], Words(answer!));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void THE_QUESTION_LISTS_EACH_THING_THAT_EXISTS_AND_NOTHING_ELSE()
    {
        WriteConfig();
        Plant("Quill.csx");
        var (plan, _) = PlanRemove("quill");
        Assert.Equal("remove Quill?", plan!.Question);
        Assert.Equal([Path.Combine("extensions", "Quill.csx")], plan.Listed.Select(l => l.Raw));

        Plant("Quill.json", "{}");
        Directory.CreateDirectory(Path.Combine(_home, "secrets"));
        File.WriteAllText(Path.Combine(_home, "secrets", "Quill.bin"), "x");
        InstalledRecord.Write(_home, e => e["Quill"] = new Installed("someone/tools", new string('a', 64)));
        Directory.CreateDirectory(Path.Combine(Dir, "quill"));
        File.WriteAllText(Path.Combine(Dir, "quill", "main.csx"), "var m = 1;\n");
        (plan, _) = PlanRemove("QUILL");
        Assert.Equal([Path.Combine("extensions", "Quill.csx"), Path.Combine("extensions", "quill"), Path.Combine("extensions", "Quill.json"), Path.Combine("secrets", "Quill.bin"), "its entry in .installed.json"],
            plan!.Listed.Select(l => l.Raw));
    }

    [Fact]
    public void A_FOLDER_WITH_NO_ENTRY_FILE_IS_NO_SOURCE()
    {
        WriteConfig();
        Directory.CreateDirectory(Path.Combine(Dir, "quill"));
        Assert.Equal(["quill is not installed"], Words(PlanRemove("quill").Answer!));
    }

    [Fact]
    public void YES_DELETES_THE_SCRIPT_RECORD_SETTINGS_SECRETS_OFF_ENTRY_AND_CACHED_DLL()
    {
        WriteConfigWith([], "\"extensions_off\":[\"quill\",\"ink\"]");
        Plant("quill.csx");
        Plant("quill.json", "{}");
        Directory.CreateDirectory(Path.Combine(_home, "secrets"));
        File.WriteAllText(Path.Combine(_home, "secrets", "quill.bin"), "x");
        InstalledRecord.Write(_home, e => { e["quill"] = new Installed("someone/tools", new string('a', 64)); e["ink"] = new Installed("someone/tools", new string('b', 64)); });
        Directory.CreateDirectory(Path.Combine(Dir, ".cache"));
        File.WriteAllText(Path.Combine(Dir, ".cache", "quill-0123456789ab.dll"), "x");
        File.WriteAllText(Path.Combine(Dir, ".cache", "quill_two-0123456789ab.dll"), "x");
        var armed = new Gatto.Core.Tools.ArmedSources();
        var r = ExtensionRepos.Remove(_home, PlanRemove("quill").Plan!, armed);
        Assert.Equal(RepoOutcome.Done, r.Outcome);
        Assert.Equal(["removed quill"], Words(r));
        Assert.False(File.Exists(Path.Combine(Dir, "quill.csx")));
        Assert.False(File.Exists(Path.Combine(Dir, "quill.json")));
        Assert.False(File.Exists(Path.Combine(_home, "secrets", "quill.bin")));
        Assert.Null(InstalledRecord.Read(_home).Of("quill"));
        Assert.NotNull(InstalledRecord.Read(_home).Of("ink"));
        Assert.False(File.Exists(Path.Combine(Dir, ".cache", "quill-0123456789ab.dll")));
        Assert.True(File.Exists(Path.Combine(Dir, ".cache", "quill_two-0123456789ab.dll")));
        Assert.DoesNotContain("\"quill\"", File.ReadAllText(Config));
        Assert.Contains("\"ink\"", File.ReadAllText(Config));
        Assert.True(armed.IsRemoved("quill"));
    }

    [HeldFact]
    public void A_SCRIPT_THAT_DOES_NOT_DELETE_STOPS_THE_REMOVE_AND_TOUCHES_NOTHING_ELSE()
    {
        WriteEndpoints();
        var script = Plant("cloudy.csx");
        Plant("cloudy.json", "{}");
        InstalledRecord.Write(_home, e => e["cloudy"] = new Installed("someone/tools", new string('a', 64)));
        var plan = PlanRemove("cloudy", Session()).Plan!;
        var armed = new Gatto.Core.Tools.ArmedSources();
        var before = Snapshot();
        RepoResult r;
        using (new Held(script, FileShare.None)) r = ExtensionRepos.Remove(_home, plan, armed);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal([Path.Combine("extensions", "cloudy.csx") + " could not be deleted"], Words(r));
        Assert.Equal(before, Snapshot());
        Assert.False(armed.IsRemoved("cloudy"));
        Assert.Equal("far", DefaultEndpoint(Config));
    }

    [HeldFact]
    public void A_FOLDER_THAT_DOES_NOT_DELETE_AFTER_ITS_FILE_DID_SAYS_BOTH_AND_TOUCHES_NOTHING_ELSE()
    {
        WriteConfig();
        Plant("quill.csx");
        Plant("quill.json", "{}");
        Directory.CreateDirectory(Path.Combine(Dir, "quill"));
        var entry = Path.Combine(Dir, "quill", "main.csx");
        File.WriteAllText(entry, "var m = 1;\n");
        var plan = PlanRemove("quill").Plan!;
        RepoResult r;
        using (new Held(entry, FileShare.None)) r = ExtensionRepos.Remove(_home, plan, null);
        Assert.Equal(RepoOutcome.Failed, r.Outcome);
        Assert.Equal([Path.Combine("extensions", "quill.csx") + " was deleted", Path.Combine("extensions", "quill") + " could not be deleted"], Words(r));
        Assert.True(File.Exists(Path.Combine(Dir, "quill.json")));
    }

    [Fact]
    public void THE_SOURCE_SERVING_THE_SESSION_IS_REFUSED_IN_A_SESSION_AND_PLANNED_ON_THE_CLI()
    {
        WriteEndpoints();
        Plant("cloudy.csx");
        var (plan, answer) = PlanRemove("cloudy", Session(serving: "cloudy"));
        Assert.Null(plan);
        Assert.Equal(["cloudy serves this session's endpoint"], Words(answer!));
        Assert.NotNull(PlanRemove("cloudy").Plan);
    }

    [Theory]
    [InlineData(true, "the next launch uses local")]
    [InlineData(false, "local has no model set")]
    public void A_LOADED_SOURCE_OWNING_THE_DEFAULT_MOVES_IT_TO_LOCAL(bool localModel, string follow)
    {
        WriteEndpoints(localModel: localModel);
        Plant("cloudy.csx");
        var plan = PlanRemove("cloudy", Session(roles: ["reader.md"])).Plan!;
        Assert.Equal([Path.Combine("extensions", "cloudy.csx"), "default_endpoint moves to local", follow, Path.Combine("roles", "reader.md") + " names far, left as it is"],
            plan.Listed.Select(l => l.Raw));
        ExtensionRepos.Remove(_home, plan, null);
        Assert.Equal("local", DefaultEndpoint(Config));
        Assert.Equal("local", Gatto.Core.Home.GattoConfig.Load(_home).DefaultEndpoint);
    }

    [Fact]
    public void A_HOME_WITH_NO_LOCAL_ENDPOINT_KEEPS_THE_KEY()
    {
        WriteEndpoints(local: false);
        Plant("cloudy.csx");
        var plan = PlanRemove("cloudy", Session()).Plan!;
        Assert.Equal([Path.Combine("extensions", "cloudy.csx")], plan.Listed.Select(l => l.Raw));
        ExtensionRepos.Remove(_home, plan, null);
        Assert.Equal("far", DefaultEndpoint(Config));
    }

    [Fact]
    public void A_SOURCE_THE_SESSION_DID_NOT_LOAD_LISTS_FILES_ALONE_AND_LEAVES_THE_DEFAULT()
    {
        WriteEndpoints();
        Plant("cloudy.csx");
        var plan = PlanRemove("cloudy", Session(loaded: false)).Plan!;
        Assert.Equal([Path.Combine("extensions", "cloudy.csx")], plan.Listed.Select(l => l.Raw));
        ExtensionRepos.Remove(_home, plan, null);
        Assert.Equal("far", DefaultEndpoint(Config));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void AN_ARMED_TOOL_IN_A_SESSION_THAT_TALKED_REREADS_THE_CONVERSATION(bool tool, bool talked, bool rereads)
    {
        WriteConfig();
        Plant("quill.csx");
        Assert.Equal(rereads, PlanRemove("quill", Session(tool: tool, talked: talked)).Plan!.Rereads);
        Assert.False(PlanRemove("quill").Plan!.Rereads);
    }

    [Fact]
    public async Task REMOVE_THEN_ADD_OF_ONE_NAME_KEEPS_THE_SOURCE_OUT_OF_THIS_SESSION()
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        await Add("quill", host);
        var armed = new Gatto.Core.Tools.ArmedSources();
        ExtensionRepos.Remove(_home, PlanRemove("quill").Plan!, armed);
        Assert.Equal(RepoOutcome.Done, (await Add("quill", host)).Outcome);
        Assert.False(armed.IsOn("quill"));
        Assert.True(armed.IsRemoved("quill"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void REMOVE_IS_REFUSED_UNDER_EITHER_FACT(bool session, bool stdin)
    {
        WriteConfig();
        Plant("quill.csx");
        var before = Snapshot();
        var (plan, answer) = PlanRemove("quill", sessionVariable: session, stdin: stdin);
        Assert.Null(plan);
        Assert.Equal(RepoOutcome.Refused, answer!.Outcome);
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ADD_IS_REFUSED_UNDER_EITHER_FACT(bool session, bool stdin)
    {
        WriteConfig("someone/tools");
        var host = new Host();
        host.Offer("someone/tools", ("quill", Quill));
        var before = Snapshot();
        Assert.Equal(RepoOutcome.Refused, (await Add("quill", host, session: session, stdin: stdin)).Outcome);
        Assert.Empty(host.Asked);
        Assert.Equal(before, Snapshot());
    }
}
