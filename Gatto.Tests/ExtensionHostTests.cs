using System.Net;
using System.Text.Json;
using Gatto.Core.Commands;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Core.Web;
using Gatto.Extensions;

namespace Gatto.Tests;

//warm Roslyn once, and keep every real-compile test in this class so xunit runs them one at a time
public sealed class RoslynWarmupFixture
{
    public RoslynWarmupFixture()
    {
        var dir = Directory.CreateTempSubdirectory("gatto-roslyn-warmup-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "warm.csx"), "var x = 1 + 1;");
            var api = ExtensionHostTests.NewApi(out _, out _);
            ExtensionHost.LoadAll(dir, api, _ => { });
        }
        catch { } //a warmup failure is tolerated and never fails the fixture.
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}

//join the e2e collection, so the process-global compile counter stays put while this class measures its delta
[Collection("e2e")]
public sealed class ExtensionHostTests : IClassFixture<RoslynWarmupFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-ext-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    //build the api the way the app does, one real CitationLedger shared by the recorder and the api. fetch runs in-process, so no test hits the network
    internal static GattoApi NewApi(out CitationLedger ledger, out GuardedFetch fetch)
    {
        var fakeHandler = new FetchHandler();
        var (api, l, f) = ExtensionHost.BuildApi(
            home: "C:\\home", cwd: "C:\\cwd",
            ledgerPath: () => null,
            prompter: () => null,
            log: _ => { },
            handler: fakeHandler,
            resolver: _ => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        ledger = l;
        fetch = f;
        return api;
    }

    private GattoApi NewApi() => NewApi(out _, out _);

    private sealed class FetchHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("hello from the web"),
            });
    }

    private void WriteFile(string name, string body) => File.WriteAllText(Path.Combine(_dir, name), body);

    //commit into a registry that already holds a built-in, so the tool-name collision case is reachable, and into a command registry with /help reserved
    private void Register(IReadOnlyList<LoadedExtension> loaded, out ToolRegistry tools, out HookBus hooks, out List<string> diags)
        => Register(loaded, out tools, out hooks, out _, out diags);

    private void Register(IReadOnlyList<LoadedExtension> loaded, out ToolRegistry tools, out HookBus hooks,
        out CommandRegistry commands, out List<string> diags)
    {
        tools = new ToolRegistry();
        tools.Register(new ShellTool());   //register a built-in so a name collision can happen.
        hooks = new HookBus();
        commands = new CommandRegistry();
        diags = new List<string>();
        var localDiags = diags;
        ExtensionHost.Commit(loaded, tools, hooks, commands, ["/help"], m => localDiags.Add(m));
    }

    [Fact]
    public async Task A_COMMAND_REGISTERS_AND_ITS_HANDLER_RUNS_WITH_THE_ARGUMENT_TEXT()
    {
        WriteFile("undo.csx", """
            Gatto.Command("/undo", "[n|path]", "list snapshots", (arg, ct) => Task.FromResult("got " + arg));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Register(loaded, out _, out _, out var commands, out var diags);
        Assert.Empty(diags);
        Assert.True(commands.TryGet("/undo", out var row));
        Assert.Equal("[n|path]", row.Args);
        Assert.Equal("list snapshots", row.Summary);
        Assert.Equal("undo.csx", row.SourceFile);
        Assert.Equal("got 2", Assert.IsType<CommandAnswer.Text>(await row.Handler("2", CancellationToken.None)).Value);
    }

    //a temp home whose extensions folder is the one LoadAll reads, so the companion lands where the script runs from
    private (GattoApi Api, string Home, string Extensions, List<string> Logs) HomeApi()
    {
        var home = Path.Combine(_dir, "home");
        var extensions = Path.Combine(home, "extensions");
        Directory.CreateDirectory(extensions);
        var logs = new List<string>();
        var (api, _, _) = ExtensionHost.BuildApi(home, _dir, () => null, () => null, logs.Add);
        return (api, home, extensions, logs);
    }

    [Fact]
    public void A_script_reads_and_writes_its_own_settings_file()
    {
        var (api, _, extensions, logs) = HomeApi();
        File.WriteAllText(Path.Combine(extensions, "alpha.csx"), """
            Settings.Set("k", 1);
            Gatto.Log(Settings.Get<int>("k").ToString());
            """);
        var diags = new List<string>();

        ExtensionHost.LoadAll(extensions, api, diags.Add);

        Assert.Empty(diags);
        Assert.Equal(["1"], logs);
        var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(extensions, "alpha.json"))).RootElement;
        Assert.Equal(1, file.GetProperty("k").GetInt32());
    }

    [Fact]
    public async Task Two_scripts_get_two_bindings_and_a_callback_of_the_first_reads_its_own_secret()
    {
        if (!OperatingSystem.IsWindows()) return;   //a script reaches the real seal only
        var (api, home, extensions, _) = HomeApi();
        File.WriteAllText(Path.Combine(extensions, "alpha.csx"), """
            Secrets.Set("t", "A");
            Gatto.Register("alpha_read", "reads alpha's secret", "{\"type\":\"object\"}",
                (a, c, t) => Task.FromResult(new ToolResult(Secrets.Get("t") ?? "none")));
            """);
        File.WriteAllText(Path.Combine(extensions, "beta.csx"), """
            Secrets.Set("t", "B");
            """);
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(extensions, api, diags.Add);

        Assert.Empty(diags);
        Assert.Equal("beta", api.CurrentExtension);   //the shared api names the last script, so a binding read from it would answer B
        var tool = loaded.Single(l => l.Name == "alpha").Registrations.Tools.Single().Tool;
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement, new FakeCtx(), CancellationToken.None);
        Assert.Equal("A", result.Text);
        Assert.True(File.Exists(Path.Combine(home, "secrets", "alpha.bin")));
        Assert.True(File.Exists(Path.Combine(home, "secrets", "beta.bin")));
    }

    [Fact]
    public void A_script_that_sets_nothing_leaves_no_companion()
    {
        var (api, home, extensions, _) = HomeApi();
        File.WriteAllText(Path.Combine(extensions, "alpha.csx"), """
            var owner = Settings.Get<string>("owner") ?? "gatto";
            var token = Secrets.Get("t");
            """);
        var diags = new List<string>();

        ExtensionHost.LoadAll(extensions, api, diags.Add);

        Assert.Empty(diags);
        Assert.False(File.Exists(Path.Combine(extensions, "alpha.json")));
        Assert.False(Directory.Exists(Path.Combine(home, "secrets")));
    }

    [Fact]
    public void A_script_declares_a_setting_by_its_kind()
    {
        var (api, _, extensions, logs) = HomeApi();
        File.WriteAllText(Path.Combine(extensions, "alpha.csx"), """
            Settings.Declare("on", SettingKind.Bool, "a toggle", false);
            Gatto.Log(Settings.Declared.Count + " " + Settings.Declared[0].Kind);
            """);
        var diags = new List<string>();

        ExtensionHost.LoadAll(extensions, api, diags.Add);

        Assert.Empty(diags);
        Assert.Equal(["1 Bool"], logs);
        Assert.False(File.Exists(Path.Combine(extensions, "alpha.json")));
    }

    [Fact]
    public async Task A_HANDLER_ANSWERS_A_LISTING_WITH_NO_USING_OF_ITS_OWN_AND_ITS_PICK_RUNS()
    {
        WriteFile("undo.csx", """
            Gatto.Command("/undo", "", "list snapshots", (arg, ct) => Task.FromResult<CommandAnswer>(arg == "" ? "none"
                : new Listing("snapshot", "restore", new[] { new ListingRow("write", new[] { "12 B" }) }, i => Task.FromResult("picked " + i), new[] { "tool", "size" })));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Register(loaded, out _, out _, out var commands, out var diags);
        Assert.Empty(diags);
        Assert.True(commands.TryGet("/undo", out var row));
        Assert.Equal("none", Assert.IsType<CommandAnswer.Text>(await row.Handler("", CancellationToken.None)).Value);
        var listing = Assert.IsType<CommandAnswer.List>(await row.Handler("x", CancellationToken.None)).Value;
        Assert.Equal(["write"], listing.Rows.Select(r => r.Label));
        Assert.Equal("picked 0", await listing.Pick(0));
    }

    [Fact]
    public void A_BUILT_IN_NAME_IS_REFUSED_NAMING_THE_FILE_AND_THE_TOOLS_STILL_LOAD()
    {
        WriteFile("mine.csx", """
            Gatto.Command("/help", "", "mine", (arg, ct) => Task.FromResult(""));
            Gatto.Register("mine_tool", "a tool", "{\"type\":\"object\"}", (a, c, t) => Task.FromResult(new ToolResult("ok")));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Register(loaded, out var tools, out _, out var commands, out var diags);
        Assert.Equal(["mine.csx: /help is gatto's"], diags);
        Assert.False(commands.TryGet("/help", out _));
        Assert.NotNull(tools.Get("mine_tool"));
    }

    //an alias name is gatto's like the command it stands for, so an extension registering it is refused at load
    [Fact]
    public void AN_ALIAS_NAME_IS_REFUSED_NAMING_THE_FILE()
    {
        WriteFile("mine.csx", """
            Gatto.Command("/clear", "", "mine", (arg, ct) => Task.FromResult(""));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        var tools = new ToolRegistry();
        var hooks = new HookBus();
        var commands = new CommandRegistry();
        var diags = new List<string>();
        ExtensionHost.Commit(loaded, tools, hooks, commands,
            [.. Gatto.Repl.Commands.SlashCommands.All.Select(c => c.Name), .. Gatto.Repl.Commands.SlashAliases.Names],
            diags.Add);
        Assert.Equal(["mine.csx: /clear is gatto's"], diags);
        Assert.False(commands.TryGet("/clear", out _));
    }

    [Fact]
    public void THE_SECOND_FILE_TO_REGISTER_A_NAME_IS_REFUSED_IN_FILE_NAME_ORDER()
    {
        WriteFile("b.csx", """Gatto.Command("/undo", "", "b", (arg, ct) => Task.FromResult("b"));""");
        WriteFile("a.csx", """Gatto.Command("/undo", "", "a", (arg, ct) => Task.FromResult("a"));""");
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Register(loaded, out _, out _, out var commands, out var diags);
        Assert.Equal(["b.csx: /undo is taken by a.csx"], diags);
        Assert.True(commands.TryGet("/undo", out var row));
        Assert.Equal("a.csx", row.SourceFile);
    }

    [Theory]
    [InlineData("/Undo")]
    [InlineData("/undo2")]
    [InlineData("undo")]
    public void AN_UPPERCASE_OR_DIGIT_BEARING_NAME_FAILS_THE_LOAD(string name)
    {
        WriteFile("bad.csx", $$"""Gatto.Command("{{name}}", "", "x", (arg, ct) => Task.FromResult(""));""");
        var diags = new List<string>();
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);
        Assert.Empty(loaded);
        Assert.Contains(diags, d => d.Contains("command name", StringComparison.Ordinal) && d.Contains(name, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""Gatto.Command("/x", "", "  ", (arg, ct) => Task.FromResult(""));""", "summary")]
    [InlineData("""Gatto.Command("/x", "", "s", (Func<string, CancellationToken, Task<string>>)null);""", "handler")]
    public void AN_EMPTY_SUMMARY_OR_A_NULL_HANDLER_FAILS_THE_LOAD_NAMING_THE_COMMAND(string body, string what)
    {
        WriteFile("bad.csx", body);
        var diags = new List<string>();
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);
        Assert.Empty(loaded);
        Assert.Contains(diags, d => d.Contains("'/x'", StringComparison.Ordinal) && d.Contains(what, StringComparison.Ordinal));
    }

    [Fact]
    public void ONE_FILE_REGISTERING_A_NAME_TWICE_KEEPS_THE_FIRST_AND_NAMES_ITSELF()
    {
        WriteFile("x.csx", """
            Gatto.Command("/undo", "", "first", (arg, ct) => Task.FromResult("1"));
            Gatto.Command("/undo", "", "second", (arg, ct) => Task.FromResult("2"));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Register(loaded, out _, out _, out var commands, out var diags);
        Assert.Equal(["x.csx: /undo is taken by x.csx"], diags);
        Assert.True(commands.TryGet("/undo", out var row));
        Assert.Equal("first", row.Summary);
    }

    [Fact]
    public async Task MinimalTool_Registers_Callable_ThrownErrorCarriesExactMessage()
    {
        WriteFile("greet.csx", """
            Gatto.Register("greet", "greets", "{\"type\":\"object\"}",
                (args, ctx, ct) => throw new Exception("boom from greet"));
            """);
        var api = NewApi();
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

        Assert.Single(loaded);
        Assert.Equal("greet", loaded[0].Name);
        var tool = loaded[0].Registrations.Tools.Single().Tool;
        Assert.Equal("greet", tool.Name);

        //the tool throws inside ExecuteAsync, and the exact message must reach the loop's error result
        var ex = await Assert.ThrowsAsync<Exception>(() =>
            tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement, new FakeCtx(), CancellationToken.None));
        Assert.Equal("boom from greet", ex.Message);
        Assert.Empty(diags);
    }

    [Fact]
    public void A_login_with_no_logged_in_check_fails_the_load_with_the_endpoint_named()
    {
        //with no way to say it already logged in, a login would run at every launch and -p would refuse forever
        WriteFile("hosted.csx", """
            Gatto.Endpoint("hosted", "https://cloud.example.test/api", models: new[] { "h1" },
                login: (screen, ct) => Task.FromResult("someone"));
            """);
        var diags = new List<string>();

        ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);

        Assert.Contains(diags, d => d.Contains("endpoint 'hosted' has a login and no loggedIn", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_script_contributes_an_endpoint_with_headers_and_a_quota_reader()
    {
        WriteFile("hosted.csx", """
            Gatto.Endpoint("hosted", "https://cloud.example.test/api", context: 4096,
                thinking: "{\"none\":null,\"high\":{\"reasoning_effort\":\"high\"}}",
                headers: ct => Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string> { ["Authorization"] = "Bearer t", ["x-account"] = "a" }),
                quota: usage => usage.TryGetProperty("left", out var n) ? new Allowance("big", AllowanceShape.Remaining, Remaining: n.GetInt64()) : null);
            """);
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);

        Assert.Empty(diags);
        var (name, config) = Assert.Single(Assert.Single(loaded).Registrations.Endpoints);
        Assert.Equal("hosted", name);
        Assert.Equal("a", (await config.Headers!(CancellationToken.None))["x-account"]);
        Assert.Equal(new Gatto.Core.Client.Allowance("big", Gatto.Core.Client.AllowanceShape.Remaining, Remaining: 7), config.Quota!(JsonDocument.Parse("{\"left\":7}").RootElement));
    }

    [Fact]
    public async Task Web_fetch_of_a_page_with_no_readable_text_says_so_to_the_model_and_the_screen()
    {
        File.WriteAllText(Path.Combine(_dir, "web_search.csx"), ShippedExtensions.Extension("web_search"));
        const string page = "<html><head><script>render()</script><style>p{}</style></head><body>\n<div id=\"app\"></div>\n</body></html>";
        var api = new GattoApi("C:\\home", "C:\\cwd",
            fetch: (url, _, _) => Task.FromResult(new FetchResult(url, "text/html", page, false)),
            recordFetch: (_, _, _) => { }, prompter: () => null, log: _ => { });
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);
        var tool = Assert.Single(loaded).Registrations.Tools.Single(t => t.Tool.Name == "web_fetch").Tool;
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{\"url\":\"https://example.com/app\"}").RootElement, new FakeCtx(), CancellationToken.None);

        Assert.Empty(diags);
        Assert.Equal("no readable text: https://example.com/app holds nothing once its scripts, styles and tags are removed", result.Text);
        Assert.Equal("no readable text", result.Gloss);
        Assert.False(result.IsError);
    }

    private sealed class FakeCtx : IToolContext
    {
        public string Cwd => "C:\\cwd";
        public string HomePath => "C:\\home";
        public IUserPrompter? Prompter => null;
    }

    [Fact]
    public void SyntaxError_ReportsFileLine_OtherExtensionsStillLoad()
    {
        WriteFile("broken.csx", "this is not valid c#$$$");
        WriteFile("ok.csx", """Gatto.Register("okay", "ok", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var api = NewApi();
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

        Assert.Single(loaded);
        Assert.Equal("okay", loaded[0].Registrations.Tools.Single().Tool.Name);
        Assert.Contains(diags, d => d.Contains("broken.csx:") && System.Text.RegularExpressions.Regex.IsMatch(d, @"broken\.csx:\d+"));
    }

    [Fact]
    public void GrantVettedReadClass_CollisionSkippedVettedExt_NeverBlessesUnvettedTool()
    {
        //both files register shared_tool, so only aaa commits, and vetting zzz must grant nothing
        const string body = """
            Gatto.Register("shared_tool", "shared", "{\"type\":\"object\"}",
                (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")),
                readClass: true);
            """;
        WriteFile("aaa.csx", body);
        WriteFile("zzz.csx", body);
        var api = NewApi();
        var loaded = ExtensionHost.LoadAll(_dir, api, _ => { });
        Assert.Equal(2, loaded.Count);

        var tools = new ToolRegistry();
        var diags = new List<string>();
        var (committed, _) = ExtensionHost.Commit(loaded, tools, new HookBus(), new CommandRegistry(), Array.Empty<string>(), diags.Add);

        Assert.Single(committed);                       //only one extension commits, zzz loses the name collision
        Assert.Equal("aaa", committed[0].Extension.Name);
        Assert.Contains(diags, d => d.Contains("zzz") && d.Contains("collides"));

        var granted = new List<string>();
        ExtensionHost.GrantVettedReadClass(committed, isVetted: src => src.Name == "zzz", granted.Add);
        Assert.Empty(granted);                          //vetting zzz grants nothing, its tool never committed

        ExtensionHost.GrantVettedReadClass(committed, isVetted: src => src.Name == "aaa", granted.Add);
        Assert.Equal("shared_tool", Assert.Single(granted));   //the control case: vetting the owner grants that tool.
    }

    [Fact]
    public void FolderExtension_LoadsSiblingHelper()
    {
        var folder = Path.Combine(_dir, "kit");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "helper.csx"), "string Greeting() => \"hi\";");
        File.WriteAllText(Path.Combine(folder, "main.csx"), """
            #load "helper.csx"
            Gatto.Register("kit_tool", Greeting(), "{\"type\":\"object\"}",
                (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));
            """);
        var api = NewApi();
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

        Assert.Single(loaded);
        Assert.Equal("kit_tool", loaded[0].Registrations.Tools.Single().Tool.Name);
    }

    [Fact]
    public void FolderExtension_LoadEscapingRoot_Fails()
    {
        //the escape target sits outside the extensions dir, so only the folder ext tries it, and the confined resolver must refuse the #load
        var outside = Path.Combine(Path.GetTempPath(), "gatto-evil-" + Guid.NewGuid().ToString("N") + ".csx");
        File.WriteAllText(outside, "// outside the folder");
        try
        {
            var folder = Path.Combine(_dir, "kit");
            Directory.CreateDirectory(folder);
            var outsideEsc = outside.Replace("\\", "\\\\");
            File.WriteAllText(Path.Combine(folder, "main.csx"), $$"""
                #load "{{outsideEsc}}"
                Gatto.Register("kit_tool", "x", "{\"type\":\"object\"}",
                    (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));
                """);
            var api = NewApi();
            var diags = new List<string>();

            var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

            Assert.Empty(loaded);
            Assert.NotEmpty(diags);
        }
        finally { try { File.Delete(outside); } catch { } }
    }

    [Fact]
    public void MidScriptThrow_RegistersNothing_SiblingUnaffected()
    {
        WriteFile("halfway.csx", """
            Gatto.Register("half", "h", "{\"type\":\"object\"}",
                (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));
            throw new System.Exception("die mid-script");
            """);
        WriteFile("good.csx", """Gatto.Register("good_tool", "g", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var api = NewApi();
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

        Assert.Single(loaded);
        Assert.Equal("good_tool", loaded[0].Registrations.Tools.Single().Tool.Name);
        var failurePath = Path.Combine(_dir, "halfway.csx");
        Assert.Contains(diags, d => d.Contains("die mid-script") && d.Contains(failurePath));
    }

    //an off source is neither compiled nor run, so nothing it would register arms itself
    [Fact]
    public void AN_OFF_SOURCE_IS_NOT_COMPILED_OR_LOADED_AND_THE_LEDGER_SAYS_OFF()
    {
        WriteFile("cards.csx", """Gatto.Command("/card", "", "a card", (arg, ct) => Task.FromResult("c"));""");
        WriteFile("fine.csx", """Gatto.Register("fine_tool", "f", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var ledger = new ExtensionLedger();
        var start = ExtensionHost.CompileCount;

        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, new HashSet<string> { "cards" }, ledger);

        Assert.Equal(["fine"], loaded.Select(l => l.Name));
        Assert.Equal(start + 1, ExtensionHost.CompileCount);
        Assert.Equal(["cards", "fine"], ledger.Names);
        Assert.True(ledger.IsOff("cards"));
        Assert.Null(ledger.ErrorOf("cards"));
    }

    [Fact]
    public void AN_UNACCEPTED_SOURCE_IS_NEITHER_COMPILED_NOR_RUN_AND_THE_LEDGER_SAYS_SO()
    {
        WriteFile("late.csx", """Gatto.Register("late_tool", "l", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var ledger = new ExtensionLedger();
        var start = ExtensionHost.CompileCount;

        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, null, ledger, accepts: _ => false);

        Assert.Empty(loaded);
        Assert.Equal(start, ExtensionHost.CompileCount);
        Assert.True(ledger.IsUnaccepted("late"));
        Assert.False(ledger.IsOff("late"));
    }

    [Fact]
    public void OFF_WINS_OVER_UNACCEPTED()
    {
        WriteFile("cards.csx", "var b = 2;");
        var ledger = new ExtensionLedger();
        var judged = new List<string>();

        ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, new HashSet<string> { "cards" }, ledger, accepts: s => { judged.Add(s.Name); return false; });

        Assert.True(ledger.IsOff("cards"));
        Assert.False(ledger.IsUnaccepted("cards"));
        Assert.Empty(judged);
    }

    [Fact]
    public void A_COMPILE_ERROR_AND_A_THROW_LAND_IN_THE_LEDGER_AS_THEIR_FIRST_LINE()
    {
        WriteFile("broken.csx", "this does not compile");
        WriteFile("throws.csx", """throw new System.Exception("no key\nsecond line");""");
        var ledger = new ExtensionLedger();

        ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, null, ledger);

        Assert.StartsWith("line 1: ", ledger.ErrorOf("broken"));
        Assert.Equal("no key", ledger.ErrorOf("throws"));
        Assert.False(ledger.IsOff("broken"));
    }

    //the hash the rows compare is the one vetting reads, kept for a loaded source and for an off one alike
    [Fact]
    public void THE_LEDGER_KEEPS_EACH_SOURCE_S_CONTENT_HASH()
    {
        WriteFile("kept.csx", "var a = 1;");
        WriteFile("cards.csx", "var b = 2;");
        var ledger = new ExtensionLedger();

        ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, new HashSet<string> { "cards" }, ledger);

        foreach (var src in ExtensionDiscovery.Discover(_dir))
            Assert.Equal(ExtensionDiscovery.ContentHash(src), ledger.HashOf(src.Name));
    }

    [Fact]
    public void A_CLASH_AT_SURVIVORS_AND_AT_COMMIT_LANDS_IN_THE_LEDGER()
    {
        WriteFile("clash.csx", """Gatto.Register("shell", "clash", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        WriteFile("late.csx", """Gatto.Register("late_tool", "l", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var ledger = new ExtensionLedger();
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, null, ledger);

        var kept = ExtensionHost.Survivors(loaded, ["shell"], [], _ => { }, ledger);
        var tools = new ToolRegistry();
        tools.Register(new StubTool("late_tool"));   //a name taken after the early pass, so only the commit sees it
        ExtensionHost.Commit(kept, tools, new HookBus(), new CommandRegistry(), [], _ => { }, ledger);

        Assert.Equal("tool 'shell' collides with an already-registered tool", ledger.ErrorOf("clash"));
        Assert.Equal("tool 'late_tool' collides with an already-registered tool", ledger.ErrorOf("late"));
    }

    //the seat's list is set before the extensions commit, so the clash check must read the raw table and not the seat
    [Fact]
    public void THE_COMMIT_SEES_A_CLASH_WITH_A_NAME_THE_SEAT_LEAVES_OUT()
    {
        WriteFile("late.csx", """Gatto.Register("late_tool", "l", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var ledger = new ExtensionLedger();
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { }, null, ledger);
        var tools = new ToolRegistry();
        tools.Register(new StubTool("late_tool"));
        tools.Allow(["grep"]);

        ExtensionHost.Commit(loaded, tools, new HookBus(), new CommandRegistry(), [], _ => { }, ledger);

        Assert.Equal("tool 'late_tool' collides with an already-registered tool", ledger.ErrorOf("late"));
    }

    //each tool and command carries its source, the one fact the off flag reads
    [Fact]
    public void COMMIT_TAGS_EACH_TOOL_AND_COMMAND_WITH_ITS_SOURCE()
    {
        WriteFile("cards.csx", """
            Gatto.Register("card_tool", "c", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));
            Gatto.Command("/card", "", "a card", (arg, ct) => Task.FromResult("c"));
            """);
        var armed = new ArmedSources();
        var tools = new ToolRegistry(armed);
        var commands = new CommandRegistry(armed);
        ExtensionHost.Commit(ExtensionHost.LoadAll(_dir, NewApi(), _ => { }), tools, new HookBus(armed), commands, [], _ => { });

        armed.Set("cards", on: false);

        Assert.Null(tools.Get("card_tool"));
        Assert.False(commands.TryGet("/card", out _));
        Assert.Equal("cards", Assert.Single(commands.RowsAll).Origin);
    }

    [Fact]
    public void NameCollisionWithBuiltin_SkipsThatExtension_OthersCommit()
    {
        WriteFile("clash.csx", """Gatto.Register("shell", "clash", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        WriteFile("fine.csx", """Gatto.Register("fine_tool", "f", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        var api = NewApi();

        var loaded = ExtensionHost.LoadAll(_dir, api, _ => { });
        Register(loaded, out var tools, out _, out var diags);

        Assert.IsType<ShellTool>(tools.Get("shell"));   //the built-in keeps the name, and the tool from clash never replaces it
        Assert.NotNull(tools.Get("fine_tool"));
        Assert.Contains(diags, d => d.Contains("extension 'clash'") && d.Contains("tool 'shell'"));
    }

    [Fact]
    public void UnknownHookEvent_IsALoadFailure()
    {
        WriteFile("badhook.csx", """Gatto.On("frobnicate", p => System.Threading.Tasks.Task.CompletedTask);""");
        var api = NewApi();
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, api, diags.Add);

        Assert.Empty(loaded);
        Assert.Contains(diags, d => d.Contains("frobnicate"));
    }

    [Fact]
    public async Task CommittedHook_FiresOnMessageEnd()
    {
        var marker = Path.Combine(_dir, "fired.txt");
        var markerJson = marker.Replace("\\", "\\\\");
        WriteFile("hook.csx", $$"""
            Gatto.On("message_end", p => { System.IO.File.WriteAllText("{{markerJson}}", "yes"); return System.Threading.Tasks.Task.CompletedTask; });
            """);
        var api = NewApi();

        var loaded = ExtensionHost.LoadAll(_dir, api, _ => { });
        var tools = new ToolRegistry();
        var hooks = new HookBus();
        ExtensionHost.Commit(loaded, tools, hooks, new CommandRegistry(), Array.Empty<string>(), _ => { });

        await hooks.EmitMessageEndAsync(new HookPayload(AssistantText: "done"));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task FetchThroughGattoHttp_RecordsToLedger()
    {
        var api = NewApi(out var ledger, out _);

        var result = await api.Http.FetchAsync("https://example.com/", CancellationToken.None);

        Assert.Equal("hello from the web", result.Text);
        Assert.Single(ledger.Entries);
        Assert.Equal("https://example.com/", ledger.Entries[0].Ref);
    }

    [Fact]
    public void Cache_HitSkipsRecompile_EditAndApiBumpForceRecompile()
    {
        WriteFile("cached.csx", """Gatto.Register("cached_tool", "c", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");

        var start = ExtensionHost.CompileCount;

        var loaded1 = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Assert.Single(loaded1);
        Assert.Equal(start + 1, ExtensionHost.CompileCount);
        var cacheDir = Path.Combine(_dir, ".cache");
        Assert.True(Directory.Exists(cacheDir));
        Assert.Single(Directory.GetFiles(cacheDir, "*.dll"));

        var loaded2 = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Assert.Single(loaded2);
        Assert.Equal("cached_tool", loaded2[0].Registrations.Tools.Single().Tool.Name);
        Assert.Equal(start + 1, ExtensionHost.CompileCount);

        WriteFile("cached.csx", """Gatto.Register("cached_tool", "c2", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");
        ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Assert.Equal(start + 2, ExtensionHost.CompileCount);

        var saved = ExtensionHost.HostApiVersionOverride;
        try
        {
            ExtensionHost.HostApiVersionOverride = "999";
            ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
            Assert.Equal(start + 3, ExtensionHost.CompileCount);
        }
        finally { ExtensionHost.HostApiVersionOverride = saved; }
    }

    //assert the quoted extension name, a dropped name would still pass

    [Fact]
    public void Policy_stages_the_trimmed_line()
    {
        var api = NewApi();
        api.BeginExtension("ask_user");
        api.Policy("  when a choice is the user's, stop and ask  ");
        Assert.Equal("when a choice is the user's, stop and ask", api.TakeStaged().Policy);
    }

    [Fact]
    public void No_policy_call_stages_no_line()
    {
        var api = NewApi();
        api.BeginExtension("quiet");
        Assert.Null(api.TakeStaged().Policy);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Policy_rejects_an_empty_line(string line)
    {
        var api = NewApi();
        api.BeginExtension("probe");
        var ex = Assert.Throws<InvalidOperationException>(() => api.Policy(line));
        Assert.Contains("'probe'", ex.Message);
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("two\r\nlines")]
    [InlineData("tab\there")]
    public void Policy_rejects_anything_that_is_not_one_line(string line)
    {
        var api = NewApi();
        api.BeginExtension("probe");
        var ex = Assert.Throws<InvalidOperationException>(() => api.Policy(line));
        Assert.Contains("'probe'", ex.Message);
    }

    [Fact]
    public void Policy_rejects_a_line_over_two_hundred_characters()
    {
        var api = NewApi();
        api.BeginExtension("at_the_boundary");
        api.Policy(new string('a', 200));                       //200 characters is exactly the limit and must be accepted
        Assert.Equal(200, api.TakeStaged().Policy!.Length);

        api.BeginExtension("over_it");
        var ex = Assert.Throws<InvalidOperationException>(() => api.Policy(new string('a', 201)));
        Assert.Contains("'over_it'", ex.Message);
        Assert.Contains("201", ex.Message);                     //the error states how far over the limit it went.
    }

    [Fact]
    public void A_second_policy_call_throws_and_the_first_line_is_the_one_staged()
    {
        var api = NewApi();
        api.BeginExtension("probe");
        api.Policy("first");
        Assert.Throws<InvalidOperationException>(() => api.Policy("second"));
        Assert.Equal("first", api.TakeStaged().Policy);         //a rejected second call must not replace the first line, which stays staged
    }

    [Fact]
    public void BeginExtension_clears_a_policy_the_previous_extension_staged()
    {
        var api = NewApi();
        api.BeginExtension("x");
        api.Policy("x's line");
        api.BeginExtension("y");
        Assert.Null(api.TakeStaged().Policy);
    }

    [Fact]
    public void TakeStaged_clears_the_policy_so_the_next_load_starts_empty()
    {
        var api = NewApi();
        api.BeginExtension("x");
        api.Policy("x's line");
        Assert.Equal("x's line", api.TakeStaged().Policy);
        Assert.Null(api.TakeStaged().Policy);
    }

    //the structural error must outrank the content error, so a blank second call is reported as a second call
    [Fact]
    public void A_second_policy_call_is_reported_as_a_second_call_even_when_it_is_also_empty()
    {
        var api = NewApi();
        api.BeginExtension("probe");
        api.Policy("first");
        var ex = Assert.Throws<InvalidOperationException>(() => api.Policy("   "));
        Assert.Contains("second policy line", ex.Message);
        Assert.DoesNotContain("must not be empty", ex.Message);
    }

    //test each claim at the site that owns it, so the ordering claim about Commit takes a hand-built list

    [Fact]
    public void A_tool_less_extension_commits_and_keeps_its_policy_line()
    {
        WriteFile("skillish.csx", """Gatto.Policy("always restate the task before starting it");""");
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });

        var (tools, extensions) = ExtensionHost.Commit(loaded, new ToolRegistry(), new HookBus(), new CommandRegistry(), Array.Empty<string>(), _ => { });

        Assert.Empty(tools);
        Assert.Single(extensions);
        Assert.Equal("always restate the task before starting it", extensions[0].Registrations.Policy);
    }

    //the lambda names no type, so a script needs no import the host does not already give it
    [Fact]
    public void A_SCRIPT_REGISTERS_A_PROVIDER_WITH_A_LAMBDA_AND_NO_NEW_IMPORT()
    {
        WriteFile("notes.csx", """Gatto.Context(r => r.Session.Seat + " " + r.Cwd);""");
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });

        var (_, extensions) = ExtensionHost.Commit(loaded, new ToolRegistry(), new HookBus(), new CommandRegistry(), Array.Empty<string>(), _ => { });

        var provider = Assert.Single(extensions).Registrations.Context!;
        Assert.Equal("gatto/m/default here", provider(new ContextRequest("here", new SessionSeat(Guid.Empty, default, "gatto/m/default"))));
    }

    [Fact]
    public void A_SCRIPT_THAT_READS_SESSION_AT_LOAD_FAILS_ALONE_WITH_THE_MESSAGE()
    {
        WriteFile("early.csx", """var seat = Gatto.Session.Seat;""");
        WriteFile("fine.csx", """Gatto.Policy("a line");""");
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);

        Assert.Equal("fine", Assert.Single(loaded).Name);
        Assert.Contains("extension 'early' failed to load: Gatto.Session has no seat until the launch has picked its role", Assert.Single(diags), StringComparison.Ordinal);
    }

    [Fact]
    public void A_collision_skipped_extension_contributes_no_line()
    {
        WriteFile("clasher.csx", """
            Gatto.Policy("never fires");
            Gatto.Register("shell", "clash", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));
            """);
        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), _ => { });
        Assert.Single(loaded);                      //the script loads fine. the collision skip happens only at commit.
        Assert.Equal("never fires", loaded[0].Registrations.Policy);

        var registry = new ToolRegistry();
        registry.Register(new ShellTool());         //register a built-in so the extension collides on its name.
        var (_, extensions) = ExtensionHost.Commit(loaded, registry, new HookBus(), new CommandRegistry(), Array.Empty<string>(), _ => { });

        Assert.Empty(extensions);                   //a skipped extension must leave no policy line.
    }

    //a script that throws must contribute nothing, including a policy line staged before the throw
    [Fact]
    public void A_script_that_throws_after_Policy_contributes_no_line()
    {
        WriteFile("doomed.csx", """
            Gatto.Policy("never fires");
            throw new System.Exception("die after the line");
            """);
        var diags = new List<string>();

        var loaded = ExtensionHost.LoadAll(_dir, NewApi(), diags.Add);
        Assert.Empty(loaded);                       //the load failed, so nothing remains to commit.
        Assert.Contains(diags, d => d.Contains("die after the line"));

        var (_, extensions) = ExtensionHost.Commit(loaded, new ToolRegistry(), new HookBus(), new CommandRegistry(), Array.Empty<string>(), _ => { });
        Assert.Empty(extensions);
    }

    [Fact]
    public void Commit_returns_committed_extensions_in_the_order_it_was_given()
    {
        var loaded = new[] { Staged("zeta", "z line"), Staged("alpha", "a line") };

        var (_, extensions) = ExtensionHost.Commit(loaded, new ToolRegistry(), new HookBus(), new CommandRegistry(), Array.Empty<string>(), _ => { });

        Assert.Equal(new[] { "zeta", "alpha" }, extensions.Select(e => e.Name).ToArray());
    }

    //hand-build the stage only for the ordering test, a builder that skips the loader would be a second way to make an extension
    private static LoadedExtension Staged(string name, string policy) =>
        new(name,
            new ExtensionSource(name, name + ".csx", new[] { name + ".csx" }),
            new StagedRegistrations(
                Array.Empty<(ITool, bool)>(),
                Array.Empty<(string, Func<HookPayload, Task>)>(),
                policy));
}
