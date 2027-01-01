using Gatto.Cli;
using Gatto.Core.Loop.Permissions;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//the real launch on the plain face, which a redirected console takes. it pins the GattoApp half the Repl facts cannot reach
[Collection("e2e")]
public class LaunchWarningsLaunchTests : IDisposable
{
    private const string Banner = "(/quit to exit, /new to reset, Ctrl+C aborts a turn)";

    private readonly string _home = Directory.CreateTempSubdirectory("gatto-lw-home-").FullName;
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-lw-cwd-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;
    private readonly TextReader _origIn = Console.In;

    public LaunchWarningsLaunchTests()
    {
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        var modelDir = Path.Combine(_home, "models", "test-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            "{\"files\":[{\"path\":\"m.gguf\",\"active\":true}],\"port\":1235,\"context\":8192}");
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Console.SetIn(_origIn);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
        //a real launch loads the extension dll and locks it for the process, so cleanup must never fail a green test
        try { Directory.Delete(_home, true); } catch { }
        try { Directory.Delete(_cwd, true); } catch { }
    }

    private async Task<(string Out, string Err)> LaunchPlain(FakeOpenAiServer server, string stdin = "/quit\n", string configExtra = "")
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            $$$"""{"endpoints":{"local":{"base_url":"{{{server.BaseUrl}}}"}},"defaults":{"local":{"model":"test-model"}},"default_endpoint":"local"{{{configExtra}}}}""");
        Environment.SetEnvironmentVariable("GATTO_HOME", _home);
        Environment.CurrentDirectory = _cwd;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Console.SetIn(new StringReader(stdin));

        Assert.Equal(0, await GattoApp.RunAsync(Array.Empty<string>()));
        return (stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task The_wild_notice_prints_once_after_the_banner()
    {
        await using var server = new FakeOpenAiServer();
        PermissionStore.Load(_home, _cwd, out _).SetWild(true, persist: true);

        var (stdout, _) = await LaunchPlain(server);

        //the glyphs follow the host, so the row is matched by its words and the marker and dot are left to the glyph set
        const string Notice = "wild mode: ON for this project, stored in your gatto home";
        var at = stdout.IndexOf(Notice, StringComparison.Ordinal);
        Assert.True(at > stdout.IndexOf(Banner, StringComparison.Ordinal) && stdout.IndexOf(Banner, StringComparison.Ordinal) >= 0, stdout);
        Assert.Equal(at, stdout.LastIndexOf(Notice, StringComparison.Ordinal));
        Assert.Matches(@"(?m)^\S wild mode: ON for this project, stored in your gatto home \S /safe to turn off\r?$", stdout);
    }

    //the user set it in gatto.json for every launch, so the launch says nothing of it until the project's own off replaces it
    [Fact]
    public async Task WILD_NEVER_HOLDS_OVER_A_HOME_WIDE_WILD_IN_THE_NEXT_LAUNCH()
    {
        await using var server = new FakeOpenAiServer();

        var (first, _) = await LaunchPlain(server, "/wild never\n/quit\n", ",\"wild\":true");
        Assert.DoesNotContain("wild mode:", first, StringComparison.Ordinal);
        Assert.Contains("wild mode off, permission prompts are back on", first, StringComparison.Ordinal);
        Assert.Contains("new sessions in this project start with wild off, \"/wild always\" changes that", first, StringComparison.Ordinal);

        var (second, _) = await LaunchPlain(server, "/wild\n/quit\n", ",\"wild\":true");
        Assert.Matches(@"(?m)^\S wild mode: off for this project\r?$", second);
        Assert.Contains("wild mode on", second, StringComparison.Ordinal);   //the toggle still turns this one session

        var (third, _) = await LaunchPlain(server, "/wild always\n/quit\n", ",\"wild\":true");
        Assert.Contains("wild mode: off for this project", third, StringComparison.Ordinal);   //the toggle before it saved nothing, and every launch says so
        var (fourth, _) = await LaunchPlain(server, "/wild\n/quit\n", ",\"wild\":true");
        Assert.Contains("wild mode off", fourth, StringComparison.Ordinal);
    }

    //the file may hold a saved off, so the home's wild waits for a file that can be read
    [Fact]
    public async Task AN_UNREADABLE_PERMISSIONS_FILE_KEEPS_A_HOME_WIDE_WILD_OFF()
    {
        await using var server = new FakeOpenAiServer();
        var path = PermissionStore.PathFor(_home, _cwd);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"wild\": fal");

        var (stdout, stderr) = await LaunchPlain(server, "/wild\n/quit\n", ",\"wild\":true");

        Assert.Contains("ignoring all grants, and wild mode stays off", stdout + stderr, StringComparison.Ordinal);
        Assert.Contains("wild mode on", stdout, StringComparison.Ordinal);   //the toggle found it off

        var (plain, plainErr) = await LaunchPlain(server, "/quit\n");   //nothing asked for wild, so the warning has nothing to add
        Assert.Contains("ignoring all grants", plain + plainErr, StringComparison.Ordinal);
        Assert.DoesNotContain("wild mode", plain + plainErr, StringComparison.Ordinal);
    }

    //a grant alone says nothing about wild, so the file it lives in leaves the word to gatto.json
    [Fact]
    public async Task A_FILE_OF_GRANTS_WITH_NO_WILD_LEAVES_A_HOME_WIDE_WILD_ON()
    {
        await using var server = new FakeOpenAiServer();
        var path = PermissionStore.PathFor(_home, _cwd);
        PermissionStore.Load(_home, _cwd, out _).GrantShellPrefix("git status", persist: true);
        Assert.DoesNotContain("wild", File.ReadAllText(path), StringComparison.Ordinal);

        var (stdout, _) = await LaunchPlain(server, "/wild\n/quit\n", ",\"wild\":true");

        Assert.Contains("wild mode off", stdout, StringComparison.Ordinal);   //the toggle found it on
    }

    //the off notice under a project veto names the file and nothing to turn off, since wild is already off
    [Fact]
    public async Task THE_VETO_NOTICE_CARRIES_NO_WAY_OFF()
    {
        await using var server = new FakeOpenAiServer();
        Support.ProjectFile.Set(_cwd, """{"wild":false}""");

        var (stdout, _) = await LaunchPlain(server, configExtra: ",\"wild\":true");

        Assert.Matches(@"(?m)^\S wild mode: off, .* sets ""wild"": false for this project\r?$", stdout);
        Assert.DoesNotContain("/safe to turn off", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WILD_NEVER_ON_A_GRANTED_FOLDER_SAVES_OFF()
    {
        await using var server = new FakeOpenAiServer();
        PermissionStore.Load(_home, _cwd, out _).SetWild(true, persist: true);

        var (stdout, _) = await LaunchPlain(server, "/wild never\n/quit\n");

        Assert.Contains("new sessions in this project start with wild off", stdout, StringComparison.Ordinal);
        Assert.False(PermissionStore.Load(_home, _cwd, out _).Wild);
    }

    //auto_serve false vetoes the start, and the launch still names the model and the command instead of opening silent
    [Fact]
    public async Task A_DECLINED_AUTO_SERVE_WITH_NOTHING_SERVING_SAYS_SO_AT_LAUNCH()
    {
        var server = new FakeOpenAiServer();
        await server.DisposeAsync();
        File.WriteAllText(Path.Combine(_home, "models", "test-model", "profile.json"),
            "{\"files\":[{\"path\":\"m.gguf\",\"active\":true}],\"port\":1235,\"context\":8192,\"auto_serve\":false}");

        var (stdout, stderr) = await LaunchPlain(server);

        Assert.Contains("nothing is serving test-model. gatto serve start test-model when you want it.", stdout + stderr, StringComparison.Ordinal);
    }

    //a server that answers /props is up, so there is nothing to hint
    [Fact]
    public async Task A_DECLINED_AUTO_SERVE_WITH_A_SERVER_ANSWERING_SAYS_NOTHING()
    {
        await using var server = new FakeOpenAiServer();
        server.PropsResponse = new FakeResponse(Body: """{"model_path": "m.gguf"}""");
        File.WriteAllText(Path.Combine(_home, "models", "test-model", "profile.json"),
            "{\"files\":[{\"path\":\"m.gguf\",\"active\":true}],\"port\":1235,\"context\":8192,\"auto_serve\":false}");

        var (stdout, stderr) = await LaunchPlain(server);

        Assert.DoesNotContain("nothing is serving", stdout + stderr, StringComparison.Ordinal);
    }

    //stderr already shows the line on the plain face, so a second copy after the banner would only repeat it
    [Fact]
    public async Task A_sink_warning_stays_on_stderr_alone_on_the_plain_face()
    {
        await using var server = new FakeOpenAiServer();
        Directory.CreateDirectory(Path.Combine(_home, "extensions"));
        File.WriteAllText(Path.Combine(_home, "extensions", "zz_broken.csx"), "throw new System.Exception(\"boom\");");
        Support.AcceptedHome.AcceptAll(_home);

        var (stdout, stderr) = await LaunchPlain(server);

        Assert.Matches(@"! extension: .*zz_broken\.csx", stderr);
        Assert.DoesNotContain("zz_broken.csx", stdout, StringComparison.Ordinal);
    }

    //a corrupt permissions file warns through the launch sink like any other row, so the plain face prints it once on stderr
    [Fact]
    public async Task A_CORRUPT_PERMISSIONS_FILE_WARNS_ONCE_THROUGH_THE_SINK()
    {
        await using var server = new FakeOpenAiServer();
        var path = PermissionStore.PathFor(_home, _cwd);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{not json");

        var (stdout, stderr) = await LaunchPlain(server);

        Assert.Matches(@"! permissions file .* ignoring all grants", stderr);
        var at = stderr.IndexOf("ignoring all grants", StringComparison.Ordinal);
        Assert.Equal(at, stderr.LastIndexOf("ignoring all grants", StringComparison.Ordinal));
        Assert.DoesNotContain("ignoring all grants", stdout, StringComparison.Ordinal);
    }
}
