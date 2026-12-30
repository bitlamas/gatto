using Gatto.Tests.Support;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Home;

namespace Gatto.Tests;

public class GattoConfigWriterTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "gatto-cfgw-" + Guid.NewGuid().ToString("N"));

    public GattoConfigWriterTests() => Directory.CreateDirectory(_home);
    public void Dispose() { try { Directory.Delete(_home, true); } catch { } }

    private string Write(string json)
    {
        var p = Path.Combine(_home, "gatto.json");
        File.WriteAllText(p, json);
        return p;
    }

    //these mutations share the extracted Mutate() core. the untouched tests above guard it, so their staying green proves the model writer kept its behavior

    [Fact]
    public void UpsertEndpoint_creates_an_endpoint_that_did_not_exist()
    {
        Write("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local"}""");

        GattoConfigWriter.UpsertEndpoint(_home, "server", "http://127.0.0.1:8080", 8192);

        var ep = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json")))
            .RootElement.GetProperty("endpoints").GetProperty("server");
        Assert.Equal("http://127.0.0.1:8080", ep.GetProperty("base_url").GetString());
        Assert.Equal(8192, ep.GetProperty("context").GetInt32());
    }

    [Fact]
    public void UpsertEndpoint_updates_in_place_and_leaves_unknown_sibling_keys_intact()
    {
        //the config file legitimately holds keys this writer does not own. a typed record round-trip would drop them, so the edit stays surgical
        Write("""
            {"endpoints":{"server":{"base_url":"http://old","context":1024,"key_env":"MY_KEY","thinking":{"low":{}}}},
             "default_endpoint":"server","theme":"dark"}
            """);

        GattoConfigWriter.UpsertEndpoint(_home, "server", "http://new", 4096);

        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        var ep = root.GetProperty("endpoints").GetProperty("server");
        Assert.Equal("http://new", ep.GetProperty("base_url").GetString());
        Assert.Equal(4096, ep.GetProperty("context").GetInt32());
        Assert.Equal("MY_KEY", ep.GetProperty("key_env").GetString());
        Assert.True(ep.TryGetProperty("thinking", out _));
        Assert.Equal("dark", root.GetProperty("theme").GetString());
    }

    [Fact]
    public void UpsertEndpoint_never_writes_a_model_or_a_llama_server_for_the_connect_path()
    {
        //the model and llama_server keys belong to the local branch only. a connect-path endpoint that grew one would undo the split between the two paths
        Write("""{"endpoints":{},"default_endpoint":"local"}""");

        GattoConfigWriter.UpsertEndpoint(_home, "server", "http://127.0.0.1:8080", 8192);

        var ep = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json")))
            .RootElement.GetProperty("endpoints").GetProperty("server");
        Assert.Equal(2, ep.EnumerateObject().Count());
        Assert.False(ep.TryGetProperty("llama_server", out _));
        Assert.False(ep.TryGetProperty("model", out _));
    }

    [Fact]
    public void UpsertEndpoint_refuses_a_nonsense_context()
    {
        //test with -1, since 0 reads as unset as easily as invalid. this guard is a backstop only, and the primary check is the fit arithmetic upstream
        Write("""{"endpoints":{},"default_endpoint":"local"}""");
        Assert.Throws<GattoConfigException>(
            () => GattoConfigWriter.UpsertEndpoint(_home, "server", "http://x", -1));
    }

    [Fact]
    public void SetConsentKey_round_trips_both_answers_as_a_visible_key()
    {
        //a remembered consent answer is a visible, revocable config key and never hidden state.
        Write("""{"endpoints":{},"default_endpoint":"local"}""");

        GattoConfigWriter.SetConsentKey(_home, "update_check", true);
        Assert.True(JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json")))
            .RootElement.GetProperty("update_check").GetBoolean());

        GattoConfigWriter.SetConsentKey(_home, "update_check", false);
        Assert.False(JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json")))
            .RootElement.GetProperty("update_check").GetBoolean());
    }

    [Fact]
    public void The_new_mutations_refuse_a_missing_home_the_same_way_the_old_one_does()
    {
        var empty = Path.Combine(_home, "nothing-here");
        Directory.CreateDirectory(empty);
        Assert.Throws<GattoConfigException>(() => GattoConfigWriter.UpsertEndpoint(empty, "s", "http://x", 1));
        Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetConsentKey(empty, "k", true));
    }

    [Fact]
    public void SetEndpointDefaultModel_ReplacesTheEntrysValue()
    {
        Write("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local","defaults":{"local":{"model":"qwen3.6-35b"}}}""");
        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");
        Assert.Equal("gemma-4-26b", Root().GetProperty("defaults").GetProperty("local").GetProperty("model").GetString());
    }

    [Fact]
    public void SetEndpointDefaultModel_AddsTheEntryWhenAbsent()
    {
        Write("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local"}""");
        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");
        Assert.Equal("gemma-4-26b", Root().GetProperty("defaults").GetProperty("local").GetProperty("model").GetString());
    }

    private JsonElement Root() => JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;

    //a write for one endpoint must leave every other entry alone
    [Fact]
    public void SetEndpointDefaultModel_WritesOnlyThatEndpointsEntry()
    {
        Write("""{"endpoints":{"local":{}},"default_endpoint":"local","defaults":{"local":{"model":"q"},"other":{"model":"o","effort":{"o":"low"}}}}""");
        GattoConfigWriter.SetEndpointDefaultModel(_home, "acme", "acme-max");

        var d = Root().GetProperty("defaults");
        Assert.Equal("acme-max", d.GetProperty("acme").GetProperty("model").GetString());
        Assert.Equal("q", d.GetProperty("local").GetProperty("model").GetString());
        var other = d.GetProperty("other");
        Assert.Equal("o", other.GetProperty("model").GetString());
        Assert.Equal("low", other.GetProperty("effort").GetProperty("o").GetString());
        Assert.Equal(2, other.EnumerateObject().Count());
    }

    [Fact]
    public void SetEndpointEffort_KeepsTheEntrysModelAndOtherLevels()
    {
        Write("""{"endpoints":{"local":{}},"default_endpoint":"local","defaults":{"acme":{"model":"acme-max","effort":{"acme-lite":"medium"}}}}""");

        GattoConfigWriter.SetEndpointEffort(_home, "acme", "acme-max", "high");

        var acme = Root().GetProperty("defaults").GetProperty("acme");
        Assert.Equal("acme-max", acme.GetProperty("model").GetString());
        Assert.Equal("high", acme.GetProperty("effort").GetProperty("acme-max").GetString());
        Assert.Equal("medium", acme.GetProperty("effort").GetProperty("acme-lite").GetString());
    }

    [Fact]
    public void SetDefaultEndpoint_ReplacesTheKey()
    {
        Write("""
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"},"server":{"base_url":"http://host:9","context":8192}},
             "default_endpoint":"local"}
            """);

        GattoConfigWriter.SetDefaultEndpoint(_home, "server");

        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        Assert.Equal("server", root.GetProperty("default_endpoint").GetString());
        //the key names an endpoint and does not define one, so the endpoints map must stay untouched.
        Assert.Equal(2, root.GetProperty("endpoints").EnumerateObject().Count());
    }

    [Fact]
    public void SetDefaultEndpoint_AddsTheKeyWhenAbsent()
    {
        Write("""{"endpoints":{"server":{"base_url":"http://host:9","context":8192}}}""");

        GattoConfigWriter.SetDefaultEndpoint(_home, "server");

        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        Assert.Equal("server", root.GetProperty("default_endpoint").GetString());
    }

    [Fact]
    public void SetDefaultEndpoint_RefusesAnEmptyName()
    {
        //an empty name would write a config whose reader throws at the next launch. the writer fails instead, where the message can still say what went wrong.
        Write("""{"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local"}""");

        Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetDefaultEndpoint(_home, "  "));

        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        Assert.Equal("local", root.GetProperty("default_endpoint").GetString());
    }

    //keys the writer does not own must survive, including the providers order. dropping or reordering any of it quietly kills the provider fallback
    [Fact]
    public void SetEndpointDefaultModel_PreservesKeysItDoesNotOwn()
    {
        Write("""
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},
             "defaults":{"local":{"model":"qwen3.6-35b"}},"default_endpoint":"local",
             "theme":"dark",
             "search":{"providers":["ddg","tavily"],"tavily":{"api_key":"dev-not-a-real-key"}}}
            """);
        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");

        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        Assert.Equal("gemma-4-26b", root.GetProperty("defaults").GetProperty("local").GetProperty("model").GetString());
        Assert.Equal("dark", root.GetProperty("theme").GetString());

        var search = root.GetProperty("search");
        Assert.Equal(
            new[] { "ddg", "tavily" },
            search.GetProperty("providers").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("dev-not-a-real-key", search.GetProperty("tavily").GetProperty("api_key").GetString());
    }

    [Fact]
    public void SetEndpointDefaultModel_LeavesNoTempFileBehind()
    {
        Write("""{"endpoints":{},"default_endpoint":"local"}""");
        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");
        Assert.Empty(Directory.GetFiles(_home, "*.tmp"));
    }

    [Fact]
    public void SetEndpointDefaultModel_MissingFile_ThrowsFriendly()
    {
        var ex = Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "x"));
        Assert.Contains("gatto.json", ex.Message);
    }

    [Fact]
    public void SetEndpointDefaultModel_CorruptJson_ThrowsFriendlyAndLeavesFileIntact()
    {
        var p = Write("{not json");
        Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "x"));
        Assert.Equal("{not json", File.ReadAllText(p));   //the file keeps its exact original bytes
    }

    //non-ASCII text must be written literally, since the config is a hand-edited file the user reads directly
    [Fact]
    public void SetEndpointDefaultModel_PreservesNonAsciiPathsLiterally()
    {
        var p = Path.Combine(_home, "gatto.json");
        //write with a UTF-8 BOM so the CJK literals survive the round-trip.
        File.WriteAllText(p, """
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local",
             "llama_server":"C:\\Users\\user\\terra 月球\\llama.cpp\\llama-server.exe"}
            """, new System.Text.UTF8Encoding(true));

        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");

        var raw = File.ReadAllText(p);
        Assert.Contains("月球", raw);
        Assert.DoesNotContain("\\u5730", raw); //the escape sequence must not appear in the raw file text either.

        var root = JsonDocument.Parse(raw).RootElement;
        Assert.Contains("月球", root.GetProperty("llama_server").GetString());
    }

    //replace must keep explicit ACL entries, the config can hold a hardened secret. the fixture sets ALLOW, since DENY would block the test process
    [Fact]
    public void SetEndpointDefaultModel_PreservesExplicitAclAcrossReplace()
    {
        if (!OperatingSystem.IsWindows()) return;

        var p = Write("""{"endpoints":{},"defaults":{"local":{"model":"orig"}},"default_endpoint":"local"}""");

        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var fileInfo = new FileInfo(p);
        var acl = fileInfo.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
        fileInfo.SetAccessControl(acl);

        //assert the ACE is in place first, so a later failure means the writer dropped it
        Assert.True(HasExplicitEveryoneAllow(p), "test setup did not actually apply the explicit ACE");

        GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "gemma-4-26b");

        Assert.True(HasExplicitEveryoneAllow(p), "explicit ACE on gatto.json must survive SetEndpointDefaultModel");

    }

    //keep this a method, CA1416 ignores the attribute on a local function. annotate rather than suppress, a blanket suppression hides the next call
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasExplicitEveryoneAllow(string path)
    {
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var acl = new FileInfo(path).GetAccessControl();
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        return rules.Cast<FileSystemAccessRule>().Any(r =>
            r.IdentityReference == everyone &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.FileSystemRights & FileSystemRights.Read) == FileSystemRights.Read);
    }

    //opening with FileShare.Read lets the read succeed and denies the move. the write phase fails, leaving the original intact and no temp file
    [HeldFact]
    public void SetEndpointDefaultModel_WriteFailure_LeavesNoTempFileAndOriginalIntact()
    {
        const string original = """{"endpoints":{},"defaults":{"local":{"model":"orig"}},"default_endpoint":"local"}""";
        var p = Write(original);

        using (new Held(p))
        {
            Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetEndpointDefaultModel(_home, "local", "new-model"));
        }

        Assert.Empty(Directory.GetFiles(_home, "*.tmp"));
        Assert.Equal(original, File.ReadAllText(p));
    }

    //a file held with no sharing fails the read, which reports in the writer's own wording, never as a raw IOException
    [Fact]
    public void A_file_held_against_the_read_reports_as_a_failed_write()
    {
        var p = Write("""{"endpoints":{},"default_endpoint":"local"}""");

        using (new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetExtensionOff(_home, "cards", off: true));
            Assert.StartsWith("could not write ", ex.Message);
        }
    }

    private string[] OffOnDisk()
    {
        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        return root.TryGetProperty("extensions", out var e) && e.TryGetProperty("off", out var off) ? [.. off.EnumerateArray().Select(n => n.GetString()!)] : [];
    }

    [Fact]
    public void SetExtensionOff_writes_the_list_sorted_and_removes_the_section_when_it_empties()
    {
        Write("""{"endpoints":{},"default_endpoint":"local","search":{"providers":["ddg"]}}""");

        GattoConfigWriter.SetExtensionOff(_home, "web_search", off: true);
        GattoConfigWriter.SetExtensionOff(_home, "cards", off: true);
        Assert.Equal(["cards", "web_search"], OffOnDisk());
        Assert.True(JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement
            .GetProperty("search").TryGetProperty("providers", out _));

        GattoConfigWriter.SetExtensionOff(_home, "cards", off: false);
        GattoConfigWriter.SetExtensionOff(_home, "web_search", off: false);
        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json"))).RootElement;
        Assert.False(root.TryGetProperty("extensions", out _));
        Assert.Equal("local", root.GetProperty("default_endpoint").GetString());
    }

    //the two lists share a section, so an emptied one leaves the other and the section goes with the last of them
    [Fact]
    public void The_off_list_and_the_repositories_share_a_section_and_neither_write_takes_the_other()
    {
        Write("""{"endpoints":{},"default_endpoint":"local"}""");
        GattoConfigWriter.SetExtensionOff(_home, "cards", off: true);
        GattoConfigWriter.AddRepo(_home, "Someone/Tools");
        var both = Root().GetProperty("extensions");
        Assert.Equal("cards", both.GetProperty("off")[0].GetString());
        Assert.Equal("someone/tools", both.GetProperty("repos")[0].GetString());

        GattoConfigWriter.SetExtensionOff(_home, "cards", off: false);
        Assert.False(Root().GetProperty("extensions").TryGetProperty("off", out _));
        Assert.Equal("someone/tools", Root().GetProperty("extensions").GetProperty("repos")[0].GetString());

        GattoConfigWriter.RemoveRepo(_home, "someone/tools");
        Assert.False(Root().TryGetProperty("extensions", out _));
    }

    [Fact]
    public void A_section_that_holds_no_object_is_replaced_by_the_list_written()
    {
        Write("""{"endpoints":{},"default_endpoint":"local","extensions":true}""");
        GattoConfigWriter.SetExtensionOff(_home, "cards", off: true);
        Assert.Equal(["cards"], OffOnDisk());
    }

    [Fact]
    public void SetExtensionOff_moves_its_one_name_and_keeps_the_others_the_file_holds()
    {
        Write("""{"endpoints":{},"default_endpoint":"local","extensions":{"off":["a"]}}""");
        GattoConfigWriter.SetExtensionOff(_home, "c", off: true);
        Assert.Equal(["a", "c"], OffOnDisk());
    }

    //the session was launched with a and b off and another process turned b on since, so a toggle of c must not write b back
    [Fact]
    public void A_toggle_writes_its_one_name_and_never_the_session_s_launch_set()
    {
        Write("""{"endpoints":{},"default_endpoint":"local","extensions":{"off":["a"]}}""");
        var armed = new Gatto.Core.Tools.ArmedSources(["a", "b"]);

        Assert.Null(Gatto.Cli.ExtensionToggle.Set(armed, _home, "c", on: false, AtATerminal));

        Assert.Equal(["a", "c"], OffOnDisk());
        Assert.False(armed.IsOn("c"));
    }

    [Fact]
    public void A_toggle_whose_write_fails_returns_its_line_and_the_flag_still_moves()
    {
        Write("""{"endpoints":{},"default_endpoint":"local"}""");
        Directory.CreateDirectory(Path.Combine(_home, "gatto.json.tmp"));
        var armed = new Gatto.Core.Tools.ArmedSources();

        var line = Gatto.Cli.ExtensionToggle.Set(armed, _home, "c", on: false, AtATerminal);

        Assert.StartsWith("could not write ", line);
        Assert.False(armed.IsOn("c"));
        Assert.Empty(OffOnDisk());
    }

    private static readonly Gatto.Cli.TerminalFacts AtATerminal = new(SessionVariable: false, StdinRedirected: false);

    private string LockPath => Path.Combine(_home, "gatto.json.lock");

    //two writers of two keys at once: each keeps its last value, since the lock orders the read, edit and move of each
    [Fact]
    public async Task Two_writers_at_once_lose_no_edit()
    {
        var p = Write("""{"endpoints":{},"default_endpoint":"local"}""");

        for (var i = 0; i < 50; i++)
        {
            var n = i;
            await Task.WhenAll(
                Task.Run(() => GattoConfigWriter.SetEndpointDefaultModel(_home, "a", $"m{n}")),
                Task.Run(() => GattoConfigWriter.SetEndpointDefaultModel(_home, "b", $"m{n}")));
            var root = JsonDocument.Parse(File.ReadAllText(p)).RootElement.GetProperty("defaults");
            Assert.Equal($"m{n}", root.GetProperty("a").GetProperty("model").GetString());
            Assert.Equal($"m{n}", root.GetProperty("b").GetProperty("model").GetString());
        }
    }

    //another program, as a virus scanner, can hold a file open for a moment, and Windows refuses to replace it until then
    [WindowsTheory]
    [InlineData("gatto.json")]
    [InlineData("profile.json")]
    [InlineData("a session")]
    public void A_file_another_program_holds_for_a_moment_is_still_saved(string kind)
    {
        var path = Write("""{"endpoints":{},"default_endpoint":"local"}""");
        Action save = () => GattoConfigWriter.SetConsentKey(_home, "consent_x", true);
        var saved = "consent_x";
        if (kind == "profile.json")
        {
            path = Path.Combine(_home, "models", "m", "profile.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"files":[{"path":"m.gguf","active":true}],"port":1,"context":8192}""");
            save = () => Gatto.Roles.Models.ModelDefaultEffort.Set(Path.Combine(_home, "models"), "m", Gatto.Roles.Models.ThinkingLevel.High);
            saved = "default_effort";
        }
        else if (kind == "a session")
        {
            var store = new Gatto.Core.Session.SessionStore(_home, _home);
            store.WriteLines(["first"]);
            path = store.CurrentPath!;
            save = () => store.WriteLines(["first", "second"]);
            saved = "second";
        }

        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        //a thread of its own, since a busy pool could let the file go after the last try
        var release = new Thread(() => { Thread.Sleep(60); held.Dispose(); });
        release.Start();
        save();
        release.Join();
        Assert.Contains(saved, File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lock_held_briefly_delays_the_write_and_one_held_past_the_bound_fails_it()
    {
        const string original = """{"endpoints":{},"default_endpoint":"local"}""";
        var p = Write(original);

        var held = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(300); held.Dispose(); });
        GattoConfigWriter.SetConsentKey(_home, "consent_x", true);
        await release;
        Assert.True(JsonDocument.Parse(File.ReadAllText(p)).RootElement.GetProperty("consent_x").GetBoolean());

        var before = File.ReadAllBytes(p);
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetConsentKey(_home, "consent_x", false));
            Assert.StartsWith("could not write ", ex.Message);
        }
        Assert.Equal(before, File.ReadAllBytes(p));
    }

    [Fact]
    public void No_lock_and_no_temp_file_is_left_after_a_write_or_after_an_edit_that_threw()
    {
        Write("""{"endpoints":{},"default_endpoint":"local"}""");
        GattoConfigWriter.SetConsentKey(_home, "consent_x", true);
        Assert.False(File.Exists(LockPath));
        Assert.Empty(Directory.GetFiles(_home, "*.tmp"));

        Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetEndpointDefaultModel(_home, " ", "m"));
        Assert.False(File.Exists(LockPath));
        Assert.Empty(Directory.GetFiles(_home, "*.tmp"));
    }

    [Fact]
    public void A_reader_does_not_take_the_lock()
    {
        Write("""{"endpoints":{"local":{"base_url":"http://x"}},"default_endpoint":"local"}""");
        using (new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("local", GattoConfig.Load(_home).DefaultEndpoint);
        }
    }

    private static string LinuxHome(UnixFileMode mode, out string config)
    {
        var home = Directory.CreateTempSubdirectory("gatto-mode-").FullName;
        config = Path.Combine(home, "gatto.json");
        File.WriteAllText(config, "{}");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(config, mode);
        return home;
    }

    //gatto.json can hold an api key, so a save keeps the mode its owner gave it
    [LinuxTheory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    public void A_SAVE_KEEPS_THE_MODE_OF_THE_FILE(UnixFileMode mode)
    {
        var home = LinuxHome(mode, out var config);
        GattoConfigWriter.SetWeightsRoot(home, "/w");
        if (OperatingSystem.IsLinux()) Assert.Equal(mode, File.GetUnixFileMode(config));
        Directory.Delete(home, recursive: true);
    }

    [LinuxFact]
    public void A_SAVE_THROUGH_A_LINK_WRITES_THE_FILE_IT_NAMES_AND_KEEPS_THE_LINK()
    {
        var home = LinuxHome(UnixFileMode.UserRead | UnixFileMode.UserWrite, out var config);
        var real = Path.Combine(home, "dotfiles.json");
        File.Move(config, real);
        File.CreateSymbolicLink(config, "dotfiles.json");
        GattoConfigWriter.SetWeightsRoot(home, "/w");
        Assert.Equal("dotfiles.json", new FileInfo(config).LinkTarget);
        Assert.Contains("/w", File.ReadAllText(real), StringComparison.Ordinal);
        Directory.Delete(home, recursive: true);
    }

    [LinuxFact]
    public void A_READ_ONLY_FILE_IS_NOT_REPLACED()
    {
        var home = LinuxHome(UnixFileMode.UserRead, out var config);
        Assert.Contains("read-only", Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetWeightsRoot(home, "/w")).Message, StringComparison.Ordinal);
        Assert.Equal("{}", File.ReadAllText(config));
        Directory.Delete(home, recursive: true);
    }

    [LinuxFact]
    public void A_NEW_HOME_AND_ITS_SESSIONS_ARE_THE_OWNERS_ALONE()
    {
        var home = Path.Combine(Directory.CreateTempSubdirectory("gatto-mode-").FullName, "home");
        GattoHome.EnsureInitialized(home);
        new Gatto.Core.Session.SessionStore(home, home).WriteLines(["{}"]);
        var session = Assert.Single(Directory.GetFiles(Path.Combine(home, "sessions")));
        if (!OperatingSystem.IsLinux()) return;
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        Assert.All([home, Path.Combine(home, "gatto.json"), session], f => Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(f) & others));
        Directory.Delete(Path.GetDirectoryName(home)!, recursive: true);
    }
}
