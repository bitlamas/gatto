using System.Net;
using Gatto.Cli;
using Gatto.Cli.Diagnose;
using Gatto.Cli.Update;
using Gatto.Core.Acquire;
using Gatto.Core.Tools;
using Gatto.Terminal;
using Gatto.Tests.Support;

namespace Gatto.Tests;

//each forced failure renders its own line with a fix, and a green run exits 0. the context checks assert whole lines, so the tree sits on a subst drive
[Collection(SubstDriveCollection.Name)]
public class DoctorTests : IDisposable
{
    private readonly SubstRoot _root = SubstRoot.Mount();
    private readonly string _home;
    private readonly string _cwd;

    //both directories sit on the mount. home must too: a test ascends from inside home, and a temp home would bring real ancestors back in reach
    public DoctorTests()
    {
        _home = _root.Dir("home");
        _cwd = _root.Dir("cwd");
    }

    public void Dispose() => _root.Dispose();   //dispose unmounts the drive and deletes the tree behind it.

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(Respond(request));
    }

    private static HttpClient HealthyClient() => new(new FakeHandler());

    private static HttpClient UnreachableClient() => new(new FakeHandler
    {
        Respond = _ => throw new HttpRequestException("connection refused"),
    });

    //what a client says when nothing listens on the port
    private static HttpClient RefusingClient() => new(new FakeHandler
    {
        Respond = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused"),
    });

    private const int Port = 1235;
    private string _modelPath = "";
    private string _llamaServerPath = "";

    private void WriteGreenHome()
    {
        _modelPath = Path.Combine(_home, "model.gguf");
        File.WriteAllText(_modelPath, "");
        _llamaServerPath = Path.Combine(_home, "llama-server.exe");
        File.WriteAllText(_llamaServerPath, "");

        var modelPathJson = _modelPath.Replace("\\", "\\\\");
        var llamaServerJson = _llamaServerPath.Replace("\\", "\\\\");

        File.WriteAllText(Path.Combine(_home, "gatto.json"), $$"""
            {
              "endpoints": { "local": { "base_url": "http://127.0.0.1:{{Port}}" } },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "test-model" } },
              "llama_server": "{{llamaServerJson}}",
              "glyphs": "unicode"
            }
            """);

        var modelDir = Path.Combine(_home, "models", "test-model");
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""{"files":[{"path":"{{modelPathJson}}","active":true}],"port":{{Port}},"context":8192}""");

        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), """{"model":"test-model"}""");

        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "# GATTO.md\n");
        //the permissions.json file is absent on purpose, since that check reports skipped on a green home
    }

    [Fact]
    public async Task AllChecksGreen_ExitsZero_EveryLineIsCheckmark()
    {
        WriteGreenHome();
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        //the two folders, the 10 checks and the 3 store rows and nothing else, since the version belongs to the shared banner
        var rows = Rows(output);
        Assert.Equal(13, rows.Count);
        Assert.StartsWith($"  home {_home} · folder {_cwd}", output.ToString(), StringComparison.Ordinal);
        Assert.All(rows[..10], l => Assert.StartsWith("✓", l));
        Assert.Contains("✓ extensions     none", rows);
        Assert.All(rows[10..], l => Assert.StartsWith("i ", l));
    }

    //each store says it is empty rather than leaving its row out
    [Fact]
    public async Task THE_STORE_ROWS_SAY_NONE_WHEN_A_STORE_IS_EMPTY_OR_ABSENT()
    {
        WriteGreenHome();
        Directory.CreateDirectory(Path.Combine(_home, "sessions"));

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i sessions       none", Line(output, "sessions"));
        Assert.Equal("i blobs          none", Line(output, "blobs"));
        Assert.Equal("i mailbox        none", Line(output, "mailbox"));
    }

    //a transcript counts and its sidecars only weigh, the oldest date is the earliest last write
    [Fact]
    public async Task THE_SESSIONS_ROW_COUNTS_TRANSCRIPTS_AND_WEIGHS_THEIR_SIDECARS()
    {
        WriteGreenHome();
        var sessions = Path.Combine(_home, "sessions");
        Directory.CreateDirectory(sessions);
        Plant(Path.Combine(sessions, "a-1.jsonl"), 1024, new DateTime(2026, 3, 4, 12, 0, 0));
        Plant(Path.Combine(sessions, "a-2.jsonl"), 1024, new DateTime(2026, 5, 6, 12, 0, 0));
        Plant(Path.Combine(sessions, "a-1.ledger.jsonl"), 1024, new DateTime(2026, 1, 2, 12, 0, 0));
        Plant(Path.Combine(sessions, "a-1.trace.jsonl"), 1024, new DateTime(2026, 1, 2, 12, 0, 0));

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i sessions       2 · 4 KB · oldest 2026-03-04", Line(output, "sessions"));
    }

    [Fact]
    public async Task THE_BLOBS_ROW_COUNTS_EVERY_IMAGE()
    {
        WriteGreenHome();
        var blobs = Path.Combine(_home, "blobs");
        Directory.CreateDirectory(blobs);
        Plant(Path.Combine(blobs, "aa.png"), 2 * 1024 * 1024, new DateTime(2026, 7, 8, 12, 0, 0));

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i blobs          1 image · 2 MB · oldest 2026-07-08", Line(output, "blobs"));
    }

    //inboxes and the archive count together, a read sidecar weighs and is not a letter
    [Fact]
    public async Task THE_MAILBOX_ROW_COUNTS_THE_LETTERS_OF_EVERY_INBOX_AND_THE_ARCHIVE()
    {
        WriteGreenHome();
        var mailbox = Path.Combine(_cwd, ".gatto", "mailbox");
        Plant(Path.Combine(mailbox, "gatto", "m", "r", "2026-09-10-x.md"), 100, new DateTime(2026, 9, 10, 12, 0, 0));
        Plant(Path.Combine(mailbox, ".archive", "gatto", "m", "r", "2026-08-01-y.md"), 100, new DateTime(2026, 8, 1, 12, 0, 0));
        Plant(Path.Combine(mailbox, ".archive", "gatto", "m", "r", "2026-08-01-y.md.read"), 100, new DateTime(2026, 7, 1, 12, 0, 0));

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i mailbox        2 letters · 1 KB · oldest 2026-08-01", Line(output, "mailbox"));
    }

    [Theory]
    [InlineData(0, "0 KB")]
    [InlineData(1, "1 KB")]
    [InlineData(1024 * 1024 - 1, "1 MB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3.0 GB")]
    public void A_STORE_SIZE_READS_IN_KB_BELOW_A_MEGABYTE(long bytes, string shown) =>
        Assert.Equal(shown, StoreWeight.Size(bytes));

    private static void Plant(string path, int bytes, DateTime written)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTime(path, written);
    }

    [Fact]
    public async Task Check1_A_SERVER_THAT_BREAKS_OFF_FAILS_WITH_THE_COMMAND_UNDER_IT()
    {
        WriteGreenHome();
        var doctor = NewDoctor(UnreachableClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal($"✗ server         http://127.0.0.1:{Port} unreachable\n{Under}run: gatto serve start test-model", Line(output, "server"));
    }

    //the state between two sessions: nothing listens where gatto would serve the default model, so the row says what a launch does and doctor passes
    [Theory]
    [InlineData("", "", "gatto starts test-model by default")]
    [InlineData(",\"auto_serve\":true", "", "gatto starts test-model by default")]
    [InlineData(",\"auto_serve\":false", "", "gatto serve start test-model")]
    [InlineData("", "own", "gatto starts test-model by default")]
    [InlineData("", "other", "gatto serve start test-model")]
    [InlineData("", "cloud", "gatto serve start test-model")]
    public async Task A_STOPPED_SERVER_IS_NO_FAILURE_AND_THE_ROW_SAYS_WHAT_STARTS_IT(string profileKey, string defaultRole, string says)
    {
        WriteGreenHome();
        var profile = Path.Combine(_home, "models", "test-model", "profile.json");
        File.WriteAllText(profile, File.ReadAllText(profile).TrimEnd('}') + profileKey + "}");
        WriteRole("own", """{"model":"test-model"}""");
        WriteRole("other", """{"model":"another"}""");
        WriteRole("cloud", """{"endpoint":"cloudy","model":"m"}""");
        if (defaultRole.Length > 0) SetDefaultRole(defaultRole);
        var output = new StringWriter();

        var exit = await NewDoctor(RefusingClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal($"i server         not running · {says}", Line(output, "server"));
    }

    //a launch with no words goes to the default endpoint, so a local model beside it starts only by its command
    [Fact]
    public async Task A_STOPPED_SERVER_BESIDE_ANOTHER_DEFAULT_ENDPOINT_NAMES_ITS_COMMAND()
    {
        WriteGreenHome();
        var path = Path.Combine(_home, "gatto.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"default_endpoint\": \"local\"", "\"default_endpoint\": \"acme\""));
        var output = new StringWriter();

        await NewDoctor(RefusingClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i server         not running · gatto serve start test-model", Line(output, "server"));
    }

    //gatto holds a live record of this one, so a refused read is a server that should answer and does not
    [Fact]
    public async Task A_SERVER_GATTO_STARTED_THAT_REFUSES_THE_READ_IS_A_FAILURE()
    {
        WriteGreenHome();
        var output = new StringWriter();

        var exit = await DoctorWith(RefusingClient(), Up("test-model", Port + 1)).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.StartsWith($"✗ server         http://127.0.0.1:{Port + 1} unreachable\n", Line(output, "server"));
    }

    //an address with no model behind it is somebody else's server, which gatto cannot start
    [Fact]
    public async Task A_LOCAL_ADDRESS_WITH_NO_MODEL_THAT_REFUSES_THE_READ_IS_A_FAILURE()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local","glyphs":"unicode"}""");
        var output = new StringWriter();

        var exit = await NewDoctor(RefusingClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.StartsWith("✗ server         http://127.0.0.1:1235 unreachable\n", Line(output, "server"));
    }

    [Fact]
    public async Task A_SERVER_THAT_ANSWERS_WITH_AN_ERROR_IS_A_FAILURE()
    {
        WriteGreenHome();
        var output = new StringWriter();

        var exit = await NewDoctor(new HttpClient(new FakeHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) }))
            .RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.StartsWith($"✗ server         http://127.0.0.1:{Port} responded 500\n", Line(output, "server"));
    }

    //one broken gatto.json is one failing row, and each row that needs it says it was not checked
    [Fact]
    public async Task A_BROKEN_GATTO_JSON_FAILS_ONE_ROW()
    {
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{ not json");
        var g = CommandBanner.GlyphsFor(_home);
        var output = new StringWriter { NewLine = "\n" };

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal(["gatto.json"], Failing(output, g));
        Assert.StartsWith($"{g.Bad} gatto.json     is not valid JSON: ", Line(output, "gatto.json"));
        foreach (var name in new[] { "server", "roles", "engines", "context files", "memory" })
            Assert.Equal($"{g.Dot} {name,-13}  not checked, gatto.json failed to load", Line(output, name));
    }

    //a profile that does not load is said by the models row alone
    [Fact]
    public async Task A_BROKEN_DEFAULT_PROFILE_FAILS_ONE_ROW()
    {
        WriteGreenHome();
        WriteLocal(null);
        File.WriteAllText(Path.Combine(_home, "models", "test-model", "profile.json"), "{ not json");
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal(["models"], Failing(output, GlyphSet.Unicode));
        Assert.Equal("· server         not checked, model 'test-model' failed to load", Line(output, "server"));
    }

    //a long row folds under its own text, and a mark never stands beside a line that is not a row's first
    [Fact]
    public async Task A_LONG_ROW_FOLDS_UNDER_ITS_TEXT_AT_THE_WIDTH_IT_IS_GIVEN()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"wild":true}""");
        var output = new StringWriter { NewLine = "\n" };

        await new Doctor(HealthyClient(), probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"), width: 80)
            .RunAsync(_home, _cwd, output, CancellationToken.None);

        var lines = output.ToString().Split('\n').Skip(1).Where(l => l.Length > 0).ToList();
        Assert.All(lines, l => Assert.True(l.Length <= 80, l));
        Assert.All(lines, l => Assert.True(l.StartsWith(Under, StringComparison.Ordinal) || "✓✗i·".Contains(l[0]), l));
        Assert.Equal("""✗ project "wild": true — a project's file can only set it to false, "/wild always" turns it on for this project """
            + $"fix {ProjectFileRow}", System.Text.RegularExpressions.Regex.Replace(Line(output, "project"), @"\s+", " "));
    }

    //a handler that holds every request until its token fires, as a server that never answers would
    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable, the delay ends only by its token");
        }
    }

    //an untimed client over a silent server, so only the check's own deadline can end the read
    [Fact]
    public async Task A_SILENT_SERVER_ENDS_AT_THE_CHECKS_OWN_DEADLINE()
    {
        WriteGreenHome();
        using var http = new HttpClient(new SilentHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var output = new StringWriter();

        var run = NewDoctor(http).RunAsync(_home, _cwd, output, CancellationToken.None);
        var first = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.True(ReferenceEquals(run, first), "the doctor never finished, so nothing bounds its read but the client");
        Assert.Equal(1, await run);
        Assert.Contains("unreachable", Line(output, "server"));
    }

    //a timeout on the client is a budget beneath every check's token, and a linked token cannot lengthen it
    [Fact]
    public void THE_DOCTOR_CLIENT_CARRIES_NO_TIMEOUT()
    {
        using var http = DoctorCommand.DoctorClient(new FakeHandler());
        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
    }

    //the resolved glyph set is used, since the harness is ascii without WT_SESSION. the unknown key fails the whole load, so the glyphs setting is never read
    [Fact]
    public async Task Check2_UnknownKeyInGattoJson_FailsWithEditFix()
    {
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local","bogus_key":true}
            """);
        var g = CommandBanner.GlyphsFor(_home);
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "gatto.json");
        Assert.StartsWith(g.Bad, line);
        Assert.Contains("unknown key", line);
        Assert.EndsWith($"\n{Under}edit {Path.Combine(_home, "gatto.json")}", line);
    }

    //the glyph set comes from the resolver, since a harness without WT_SESSION is an ascii host and no gatto.json here pins it
    [Fact]
    public async Task Check2_MissingGattoJson_IsAFailureNotASilentPass()
    {
        var g = CommandBanner.GlyphsFor(_home);
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "gatto.json");
        Assert.StartsWith(g.Bad, line);
        Assert.Contains("no gatto.json at", line);
    }

    //the weights in their usual place are under the home the top line names, so the row spells no folder
    [Fact]
    public async Task Check3_THE_MODELS_ROW_NAMES_NO_FOLDER_WHEN_THE_WEIGHTS_ARE_IN_THE_HOME()
    {
        WriteGreenHome();
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("✓ models         1, all consistent", Line(output, "models"));
    }

    //a model under the old root must still be found after the root moves, so assert it instead of trusting the model_path claim
    [Fact]
    public async Task Check3_AModelUnderTheOldRoot_IsStillFoundAfterTheRootMoves()
    {
        WriteGreenHome();
        //insert the key after the opening brace, since trimming trailing braces leaves broken json that reads as an ignored key
        var path = Path.Combine(_home, "gatto.json");
        var config = File.ReadAllText(path);
        File.WriteAllText(path, string.Concat("{\"weights_root\":\"D:\\\\elsewhere\",",
                config.AsSpan(config.IndexOf('{') + 1)));

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        //assert on the models line rather than the exit, which sums every check and turns red for unrelated failures
        var line = Line(output, "models");
        Assert.StartsWith("✓", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not found", line, StringComparison.Ordinal);
        Assert.EndsWith(@"1, all consistent · weights in D:\elsewhere", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check3_ModelModelFileMissing_FailsNamingTheModelAndPath()
    {
        WriteGreenHome();
        File.Delete(_modelPath);   //the profile still references the file after this delete.
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "models");
        Assert.StartsWith("✗", line);
        Assert.Contains("'test-model'", line);
        Assert.Contains("model file not found", line);
        Assert.Contains("fix the listed model(s)", line);
        Assert.EndsWith($"or their files under {Path.Combine(_home, "models")}", line.TrimEnd('\r'));
    }

    [Fact]
    public async Task Check3_ModelProjectorMissing_FailsNamingITasTheProjectorNotTheModel()
    {
        //a missing projector file must fail the check, and its line must name the projector instead of the model
        WriteGreenHome();
        var projector = Path.Combine(_home, "mmproj-model-BF16.gguf");   //the projector path is deliberately never written to disk.
        var modelDir = Path.Combine(_home, "models", "test-model");
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""
            {"files":[{"path":"{{_modelPath.Replace("\\", "\\\\")}}","active":true}],
             "mmproj":"{{projector.Replace("\\", "\\\\")}}",
             "port":{{Port}},"context":8192}
            """);
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "models");
        Assert.Contains("'test-model'", line);
        Assert.Contains("vision projector", line);
        Assert.Contains(projector, line);
        Assert.DoesNotContain("model file not found", line);   //only the projector is missing, so the model phrase must stay out.
    }

    //a server can start on a port its profile does not name, so base_url on another port is no model problem
    [Fact]
    public async Task Check3_a_local_base_url_on_another_port_than_the_default_models_is_no_model_problem()
    {
        WriteGreenHome();
        WriteLocal("http://127.0.0.1:9999");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith("✓", Line(output, "models"));
    }

    //rewrites gatto.json of the green home with the local endpoint's base_url, or with none
    private void WriteLocal(string? baseUrl) =>
        File.WriteAllText(Path.Combine(_home, "gatto.json"), $$"""
            {
              "endpoints": { "local": {{(baseUrl is null ? "{}" : $"{{ \"base_url\": \"{baseUrl}\" }}")}} },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "test-model" } },
              "llama_server": "{{_llamaServerPath.Replace("\\", "\\\\")}}",
              "glyphs": "unicode"
            }
            """);

    //every url the doctor reads, each answered healthy
    private static HttpClient RecordingClient(List<string> seen) => new(new FakeHandler
    {
        Respond = req => { lock (seen) seen.Add(req.RequestUri!.ToString()); return new HttpResponseMessage(HttpStatusCode.OK); },
    });

    private Doctor DoctorWith(HttpClient http, params Gatto.Roles.Serve.RunningInfo[] running) =>
        new(http, probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"), runningServers: () => running);

    private static Gatto.Roles.Serve.RunningInfo Up(string model, int port) => new(model, port, "2026-09-15T12:00:00Z");

    //the default started on a moved port answers there, whatever base_url names
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check1_reads_the_default_models_record_port(bool baseUrlSet)
    {
        WriteGreenHome();
        WriteLocal(baseUrlSet ? $"http://127.0.0.1:{Port}" : null);
        var seen = new List<string>();
        var output = new StringWriter();

        var exit = await DoctorWith(RecordingClient(seen), Up("test-model", Port + 1)).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal($"✓ server         running at http://127.0.0.1:{Port + 1}", Line(output, "server"));
        Assert.Equal([$"http://127.0.0.1:{Port + 1}/health"], seen.Where(u => u.EndsWith("/health", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check1_with_no_record_probes_base_url_else_the_profiles_port(bool baseUrlSet)
    {
        WriteGreenHome();
        WriteLocal(baseUrlSet ? "http://127.0.0.1:9999" : null);
        var seen = new List<string>();
        var output = new StringWriter();

        var exit = await DoctorWith(RecordingClient(seen)).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal([baseUrlSet ? "http://127.0.0.1:9999/health" : $"http://127.0.0.1:{Port}/health"],
            seen.Where(u => u.EndsWith("/health", StringComparison.Ordinal)));
    }

    //another model's server on the default's port would answer the probe, so the row says the default is not running and sends nothing
    [Fact]
    public async Task Check1_with_the_default_down_and_another_of_ours_on_its_port_says_not_served()
    {
        WriteGreenHome();
        WriteLocal(null);
        var seen = new List<string>();
        var output = new StringWriter();

        var exit = await DoctorWith(RecordingClient(seen), Up("other-model", Port)).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("i server         not running · gatto starts test-model by default", Line(output, "server"));
        Assert.DoesNotContain(seen, u => u.EndsWith("/health", StringComparison.Ordinal));
    }

    //an extension may contribute the default endpoint, and doctor runs no extension, so a role resolving there is not a problem
    [Fact]
    public async Task A_default_endpoint_outside_gatto_json_is_no_role_problem()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{}},"default_endpoint":"acme","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), "{}");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.StartsWith("✓", Line(output, "roles"));
    }

    //a home whose default endpoint an extension contributes, with the roles and companion files a test names
    private async Task<StringWriter> DoctorOnContributed(string[] roles, params (string Name, string Json)[] companions)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{}},"default_endpoint":"acme","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        foreach (var r in roles) File.WriteAllText(Path.Combine(rolesDir, r + ".json"), r == "pinned" ? """{"model":"own"}""" : "{}");
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        foreach (var (name, json) in companions) File.WriteAllText(Path.Combine(extDir, name + ".json"), json);
        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);
        return output;
    }

    [Fact]
    public async Task A_contributed_default_endpoint_with_one_companion_passes()
    {
        var output = await DoctorOnContributed(["generalist"], ("acmeext", """{"defaults":{"acme":{"model":"a1"}}}"""));

        Assert.StartsWith("✓", Line(output, "roles"));
        Assert.DoesNotContain("companions", output.ToString());
    }

    [Fact]
    public async Task A_contributed_default_endpoint_whose_companion_holds_no_model_names_that_file()
    {
        var output = await DoctorOnContributed(["generalist"], ("acmeext", """{"defaults":{"acme":{"effort":{"a1":"high"}}}}"""));

        var line = Line(output, "roles");
        Assert.StartsWith("✗", line);
        Assert.Contains("set defaults.acme.model in " + Path.Combine(_home, "extensions", "acmeext.json"), line);
    }

    [Fact]
    public async Task A_role_naming_its_own_model_on_a_contributed_endpoint_passes_with_no_companion()
    {
        var output = await DoctorOnContributed(["pinned"]);

        Assert.StartsWith("✓", Line(output, "roles"));
    }

    [Fact]
    public async Task Two_companions_for_one_endpoint_are_one_line_per_endpoint_naming_both_in_file_order()
    {
        var output = await DoctorOnContributed(["generalist", "reviewer"],
            ("beta", """{"defaults":{"acme":{"model":"b1"}}}"""),
            ("alpha", """{"defaults":{"acme":{"model":"a1"}}}"""));

        var line = Line(output, "companions");
        Assert.StartsWith("✗", line);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(output.ToString(), "is in 2 companion files"));
        Assert.Contains("endpoint 'acme': defaults.acme is in 2 companion files: ", line);
        var a = line.IndexOf(Path.Combine(_home, "extensions", "alpha.json"), StringComparison.Ordinal);
        var b = line.IndexOf(Path.Combine(_home, "extensions", "beta.json"), StringComparison.Ordinal);
        Assert.True(a > 0 && b > a, line);
        Assert.Contains("fix or remove the listed file(s) under " + Path.Combine(_home, "extensions"), line);
        Assert.StartsWith("✓", Line(output, "roles"));   //the role files are not what needs the fix
    }

    [Fact]
    public async Task A_companion_that_does_not_parse_is_a_problem_line()
    {
        var output = await DoctorOnContributed(["generalist"], ("broken", "{not json"));

        var line = Line(output, "companions");
        Assert.StartsWith("✗", line);
        Assert.Contains(Path.Combine(_home, "extensions", "broken.json") + " is not valid JSON", line);
        Assert.StartsWith("✓", Line(output, "roles"));
    }

    //a bare launch takes the first listed model when nothing is saved, so the role check agrees with the launch and the door
    [Fact]
    public async Task A_configured_endpoint_with_a_models_list_and_no_saved_default_is_no_role_problem()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{},"cloudy":{"base_url":"https://cloudy.example.test/v1","models":["m1","m2"]}},"default_endpoint":"cloudy","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), "{}");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.StartsWith("✓", Line(output, "roles"));
    }

    //the legacy key belongs to the default endpoint, so a cloud default never reaches the local port derivation
    [Fact]
    public async Task The_server_check_reads_the_local_entry_not_another_endpoints_default()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{},"r":{"base_url":"https://r.test"}},"defaults":{"r":{"model":"remote-model"}},"default_endpoint":"r","glyphs":"unicode"}
            """);

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var serverLine = Line(output, "server");
        Assert.StartsWith("✓", serverLine);
        Assert.Contains("skipped", serverLine);
        Assert.DoesNotContain("remote-model", serverLine);
    }

    //the home the connect road of setup writes: the starter's empty local entry beside the server it connected to
    [Fact]
    public async Task A_connect_road_home_skips_the_local_server_check_and_does_not_send_the_user_to_setup()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{},"server":{"base_url":"http://127.0.0.1:1235","context":131072}},"default_endpoint":"server","defaults":{"server":{"model":"some-model.gguf"}},"glyphs":"unicode"}
            """);

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var serverLine = Line(output, "server");
        Assert.Equal("✓ server         skipped · no local model set up, the default endpoint is 'server'", serverLine);
        Assert.DoesNotContain("gatto setup", serverLine);
    }

    [Fact]
    public async Task NoModelsAtAll_Check3AndCheck5Skip_Check1HasNothingToProbe()
    {
        //no local model exists, and the endpoint names no base URL. with no default model either, the server check has no port to probe
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{}},"default_endpoint":"local","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), "{}");
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "# GATTO.md\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);   //the server check fails here, since there is nothing to probe and no model to derive a port from
        var serverLine = Line(output, "server");
        //a fresh home has no model and no address, so the row hands over to setup instead of a gatto.json edit, and no role repeats it
        Assert.Equal($"✗ server         no model is set up\n{Under}run: gatto setup", serverLine);
        Assert.Equal(["server"], Failing(output, GlyphSet.Unicode));

        var modelsLine = Line(output, "models");
        Assert.StartsWith("✓", modelsLine);
        Assert.Contains("none configured", modelsLine);

        var llamaLine = Line(output, "engines");
        Assert.StartsWith("✓", llamaLine);
        Assert.Contains("skipped", llamaLine);
    }

    [Fact]
    public async Task Check4_AnUnreadableRoleFile_NamesTheRoleAndTheReason()
    {
        //a role file doctor cannot use must be reported by name and with a reason
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "roles", "generalist.json"), """{"surprise":1}""");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "roles");
        Assert.StartsWith("✗", line);
        Assert.Contains("'generalist'", line);
        Assert.Contains("surprise", line);            //the failure line names the unknown key itself.
        Assert.Contains("fix the listed role file", line);
    }

    private void WriteRole(string name, string json)
    {
        Directory.CreateDirectory(Path.Combine(_home, "roles"));
        File.WriteAllText(Path.Combine(_home, "roles", $"{name}.json"), json);
    }

    private static string[] TintLines(StringWriter output) =>
        output.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("i tint ", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task A_DARK_TINT_GETS_ONE_INFO_LINE_PER_GROUND_IT_FAILS()
    {
        WriteGreenHome();
        WriteRole("dim", """{ "tint": "#101010" }""");
        WriteRole("pale", """{ "tint": "#F0F0F0" }""");
        WriteRole("both", """{ "tint": "#101010", "tint_light": "#F0F0F0" }""");
        WriteRole("edge", """{ "tint": "#747474" }""");
        WriteRole("fine", """{ "tint": "#757575" }""");
        WriteRole("teal", """{ "tint": "#0E7C86" }""");
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith("✓", Line(output, "roles"));
        Assert.Equal(new[]
        {
            "i tint           both #101010 reads at 1.1:1 on black",
            "i tint           both #F0F0F0 reads at 1.1:1 on white",
            "i tint           dim #101010 reads at 1.1:1 on black",
            "i tint           edge #747474 reads at 4.4:1 on black",
            "i tint           pale #F0F0F0 reads at 1.1:1 on white",
            "i tint           teal #0E7C86 reads at 4.2:1 on black",
        }, TintLines(output));
    }

    //every shipped tint reads at 4.5:1 or more on its ground, so a colour that slips under the line shows here by name
    [Fact]
    public async Task THE_SHIPPED_ROLES_PRINT_NO_TINT_LINE()
    {
        WriteGreenHome();
        Gatto.Extensions.ShippedExtensions.EnsureWritten(_home);   //the real shipped files, as a first launch writes them
        var output = new StringWriter();

        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Contains("reviewer", Gatto.Roles.RoleFile.ListNames(Path.Combine(_home, "roles")));
        Assert.StartsWith("✓", Line(output, "roles"));
        Assert.Empty(TintLines(output));
    }

    [Fact]
    public async Task A_ROLE_WITHOUT_A_TINT_PRINTS_NO_TINT_LINE()
    {
        WriteGreenHome();
        WriteRole("plain", "{}");
        var output = new StringWriter();

        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Empty(TintLines(output));
    }

    [Fact]
    public async Task A_DEFAULT_ROLE_NAMING_NO_FILE_FAILS_THE_ROLES_LINE()
    {
        WriteGreenHome();
        SetDefaultRole("ghost");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "roles");
        Assert.StartsWith("✗", line);
        Assert.Contains("default_role names 'ghost'", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_DEFAULT_ROLE_WITH_ITS_FILE_IS_NAMED_ON_THE_GREEN_LINE()
    {
        WriteGreenHome();
        SetDefaultRole("coder");
        File.WriteAllText(Path.Combine(_home, "roles", "coder.json"), """{"model":"test-model"}""");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "roles");
        Assert.StartsWith("✓", line);
        Assert.EndsWith("default_role is coder", line.TrimEnd(), StringComparison.Ordinal);
    }

    //the launch resolves a name against the files ignoring case, so the doctor must pass what the launch runs
    [Fact]
    public async Task A_DEFAULT_ROLE_CASED_UNLIKE_ITS_FILE_STAYS_GREEN()
    {
        WriteGreenHome();
        SetDefaultRole("Coder");
        File.WriteAllText(Path.Combine(_home, "roles", "coder.json"), """{"model":"test-model"}""");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith("✓", Line(output, "roles"));
    }

    private void SetDefaultRole(string name)
    {
        var path = Path.Combine(_home, "gatto.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"default_endpoint\": \"local\",", $"\"default_endpoint\": \"local\", \"default_role\": \"{name}\","));
    }

    [Fact]
    public async Task Check4_A_HOME_WITH_NO_ROLE_FILE_PASSES()
    {
        //the seat with no role needs no file, so an empty roles folder is a working home and the row gives no advice
        WriteGreenHome();
        Directory.Delete(Path.Combine(_home, "roles"), recursive: true);

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();
        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("✓ roles          no role files found", Line(output, "roles"));
    }

    //a home with no role file still checks default_role, or doctor passes a home whose every bare launch exits 2
    [Theory]
    [InlineData("ghost", false)]
    [InlineData("default", true)]
    [InlineData("DEFAULT", true)]
    public async Task Check4_DEFAULT_ROLE_IS_CHECKED_WITH_NO_ROLE_FILE_AND_DEFAULT_PASSES(string defaultRole, bool passes)
    {
        WriteGreenHome();
        Directory.Delete(Path.Combine(_home, "roles"), recursive: true);
        var config = Path.Combine(_home, "gatto.json");
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"glyphs\": \"unicode\"", $"\"glyphs\": \"unicode\", \"default_role\": \"{defaultRole}\""));

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();
        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "roles");
        Assert.Equal(passes, !line.Contains("does not exist", StringComparison.Ordinal));
        if (!passes) Assert.Contains($"default_role names 'ghost', and {Path.Combine("roles", "ghost.json")} does not exist", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check4_A_ROLE_WITH_NO_MODEL_KEY_RESOLVES_VIA_DEFAULT_MODEL_AND_STAYS_GREEN()
    {
        //a role with no model key resolves through the default model, the same precedence the launch path uses
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "roles", "seat.json"), "{}");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith("✓", Line(output, "roles"));
    }

    [Fact]
    public async Task Check4_A_LOCAL_role_carrying_the_single_MODEL_key_is_not_a_problem()
    {
        //a role's single model key is resolved by endpoint kind, so on a local endpoint it is a pass
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "roles", "generalist.json"), """{"model":"test-model"}""");
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith("✓", Line(output, "roles"));
    }

    [Fact]
    public async Task Check4_A_CLOUD_role_with_no_model_anywhere_is_still_a_doctor_problem()
    {
        //a cloud role with no model must still fail doctor, so the guard must cover the cloud side too
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"cloudy":{"base_url":"https://example.invalid"}},"default_endpoint":"cloudy","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), "{}");   //neither the role nor the config supplies a model here.
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "# GATTO.md\n");

        var handler = new FakeHandler { Respond = req =>
            req.RequestUri!.AbsolutePath.EndsWith("/v1/models")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) };
        var doctor = NewDoctor(new HttpClient(handler));
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "roles");
        Assert.StartsWith("✗", line);
        Assert.Contains("'generalist'", line);
    }

    [Fact]
    public async Task ExtensionsCheck_BrokenScript_ListsFileLineAndFailsAlone()
    {
        WriteGreenHome();
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "broken.csx"), "this is not valid c#$$$");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "extensions");
        Assert.StartsWith("✗", line);
        Assert.Matches(@"broken\.csx:\d+", line);
        Assert.Contains("fix the listed extension script", line);

        //a broken extension must fail only its own check, leaving every other line green.
        foreach (var l in Rows(output))
            if (l != line && !l.StartsWith("i "))
                Assert.StartsWith("✓", l);
    }

    //the roles line has the same fix hint, and it must carry the folder a user can open, not a placeholder
    [Fact]
    public async Task RolesCheck_BrokenRole_NamesTheRealDirectory_NoLeftBrace()
    {
        WriteGreenHome();
        var rolesDir = Path.Combine(_home, "roles");
        File.WriteAllText(Path.Combine(rolesDir, "broken.json"), "{ not json");

        var output = new StringWriter();
        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "roles");
        Assert.Contains(rolesDir, line, StringComparison.Ordinal);
        Assert.DoesNotContain("{", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtensionsCheck_BrokenScript_NamesTheRealDirectory_NoLeftBrace()
    {
        //the line must carry the directory a user can open, not an uninterpolated placeholder
        WriteGreenHome();
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "broken.csx"), "this is not valid c#$$$");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "extensions");
        Assert.Contains(extDir, line, StringComparison.Ordinal);
        Assert.DoesNotContain("{", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtensionsCheck_OlderUnmodifiedShippedCopyThatFailsCompiling_PassesWithANote()
    {
        //an unmodified shipped copy of an earlier revision sits on disk until the next launch rewrites it, so its compile failure is not the user's to fix
        WriteGreenHome();
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        var old = "this is not valid c#$$$";
        File.WriteAllText(Path.Combine(extDir, "ask_user.csx"), old);
        var historical = new HashSet<string>(StringComparer.Ordinal)
        {
            Gatto.Extensions.ShippedExtensions.VettedHashFor("extensions/ask_user.csx", old),
        };

        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            shippedHistorical: historical);
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "extensions");
        Assert.StartsWith("✓", line);
        Assert.Contains("ask_user.csx is an older shipped copy, the next gatto launch updates it", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtensionsCheck_FailingFileOutsideTheHistoricalSet_StillFailsTheCheck()
    {
        //a hash the set does not hold is a user copy, edited or not, and its compile failure fails the check as any other
        WriteGreenHome();
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "ask_user.csx"), "this is not valid c#$$$ edited by me");
        var historical = new HashSet<string>(StringComparer.Ordinal)
        {
            Gatto.Extensions.ShippedExtensions.VettedHashFor("extensions/ask_user.csx", "some other old text"),
        };

        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            shippedHistorical: historical);
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "extensions");
        Assert.StartsWith("✗", line);
        Assert.Contains("fix the listed extension script", line);
        Assert.DoesNotContain("older shipped copy", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtensionsCheck_ValidScript_CountsAndStaysGreen()
    {
        WriteGreenHome();
        var extDir = Path.Combine(_home, "extensions");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "ok.csx"),
            """Gatto.Register("ok_tool", "ok", "{\"type\":\"object\"}", (a,c,t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "extensions");
        Assert.StartsWith("✓", line);
        Assert.EndsWith("1 compile", line);
    }

    [Fact]
    public async Task Check5_LlamaServerNotSet_FailsWithSetFix()
    {
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "gatto.json"), $$"""
            {
              "endpoints": { "local": { "base_url": "http://127.0.0.1:{{Port}}" } },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "test-model" } },
              "glyphs": "unicode"
            }
            """);
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "engine");
        Assert.StartsWith($"✗ engine         not set\n{Under}set \"llama_server\" in gatto.json", line);
    }

    [Fact]
    public async Task Check5_LlamaServerPathMissing_FailsNamingThePath()
    {
        WriteGreenHome();
        File.Delete(_llamaServerPath);
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "engine");
        Assert.StartsWith("✗", line);
        Assert.Contains("does not exist", line);
        Assert.Contains($"\n{Under}fix \"llama_server\"", line);
    }

    //the Visual C++ cause may appear only when the probe reports the runtime absent, so the false case must not name it
    [Theory]
    [InlineData(true, "Visual C++ Redistributable", "cudart")]
    [InlineData(false, "extracted into the same folder", "Visual C++")]
    public async Task Check5_A_DLL_NOT_FOUND_DEATH_names_the_CRT_only_on_the_discriminator(
        bool vcRuntimeAbsent, string mustSay, string mustNotSay)
    {
        WriteGreenHome();
        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.DllNotFound,
                "exited with STATUS_DLL_NOT_FOUND", VcRuntimeAbsent: vcRuntimeAbsent));
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "engine");
        Assert.StartsWith("✗", line);
        Assert.Contains(mustSay, line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(mustNotSay, line, StringComparison.OrdinalIgnoreCase);
    }

    //the line must name the sibling program and the file that should be there, since naming the fault alone sends the user in circles
    [Fact]
    public async Task Check5_A_KNOWN_SIBLING_IS_NAMED_and_so_is_the_file_that_should_be_there()
    {
        WriteGreenHome();
        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.KnownSibling,
                "a known llama.cpp release program, not the server", SiblingName: "llama-cli.exe"));
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var line = Line(output, "engine");
        Assert.StartsWith("✗", line);
        Assert.Contains("llama-cli.exe", line, StringComparison.Ordinal);
        //a check for the server name alone would pass on the configured path, so assert the guidance clause itself
        Assert.Contains($"point it at {Gatto.Core.Acquire.LlamaSiblings.ServerName}", line,
            StringComparison.Ordinal);
    }

    //a profile naming its own engine, the one serve starts, so its row names the profile and its file
    private void WriteProfileEngine(string enginePath)
    {
        File.WriteAllText(Path.Combine(_home, "models", "test-model", "profile.json"),
            $$"""{"files":[{"path":"{{_modelPath.Replace("\\", "\\\\")}}","active":true}],"port":{{Port}},"context":8192,"llama_server":"{{enginePath.Replace("\\", "\\\\")}}"}""");
    }

    [Fact]
    public async Task Check5b_A_profile_engine_that_is_missing_fails_its_own_row_and_names_the_profile()
    {
        WriteGreenHome();
        var missing = Path.Combine(_home, "engines", "b11906", "llama-server.exe");
        WriteProfileEngine(missing);
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.StartsWith("✓", Line(output, "engines"));
        var line = Line(output, "engine");
        Assert.StartsWith("✗", line);
        Assert.Contains(missing + " does not exist", line, StringComparison.Ordinal);
        Assert.Contains("fix \"llama_server\" in " + Path.Combine("models", "test-model", "profile.json"), line, StringComparison.Ordinal);
    }

    //the probe runs on the profile's own path, so a stub exe beside missing DLLs fails there while the global engine passes
    [Fact]
    public async Task Check5b_A_profile_engine_is_probed_on_its_own_path()
    {
        WriteGreenHome();
        var stub = Path.Combine(_home, "engines", "stub", "llama-server.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
        File.WriteAllText(stub, "");
        WriteProfileEngine(stub);
        var probed = new List<string>();
        var doctor = new Doctor(HealthyClient(), probeBinary: p =>
        {
            probed.Add(p);
            return p == stub
                ? new ProbeResult(ProbeShape.DllNotFound, "exited with STATUS_DLL_NOT_FOUND")
                : new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)");
        });
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal([_llamaServerPath, stub], probed);
        Assert.StartsWith("✓", Line(output, "engines"));
        var line = Line(output, "engine");
        Assert.StartsWith("✗", line);
        Assert.Contains($"{stub}, the engine of test-model · exited with STATUS_DLL_NOT_FOUND", line, StringComparison.Ordinal);
    }

    //a profile with no engine of its own adds no row, the global row speaks for it
    [Fact]
    public async Task Check5b_A_profile_without_its_own_engine_adds_no_row()
    {
        WriteGreenHome();
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal([$"✓ engines        {_llamaServerPath}"], EngineRows(output));
    }

    //another model whose profile names an engine, on its own port so the models check stays green
    private void WriteModel(string id, int port, string enginePath)
    {
        var dir = Path.Combine(_home, "models", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"),
            $$"""{"files":[{"path":"{{_modelPath.Replace("\\", "\\\\")}}","active":true}],"port":{{port}},"context":8192,"llama_server":"{{enginePath.Replace("\\", "\\\\")}}"}""");
    }

    private static List<string> EngineRows(StringWriter output) =>
        [.. Rows(output).Where(l => l[2..].StartsWith("engine", StringComparison.Ordinal))];

    //the profiles on one engine share its probe, a path spelled in another case included, and the engines that start share a row
    [Fact]
    public async Task Check5_Profiles_on_one_engine_share_one_probe_and_the_engines_share_one_row()
    {
        WriteGreenHome();
        WriteProfileEngine(_llamaServerPath);
        WriteModel("second-model", Port + 1, _llamaServerPath.ToUpperInvariant());
        var other = Path.Combine(_home, "engines", "own", "llama-server.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "");
        WriteModel("third-model", Port + 2, other);
        var probed = new List<string>();
        var doctor = new Doctor(HealthyClient(), probeBinary: p =>
        {
            probed.Add(p);
            return new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)");
        });
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal([_llamaServerPath, other], probed);
        Assert.Equal([$"✓ engines        {_llamaServerPath}, gatto.json and 2 profiles · {other}, 1 profile"], EngineRows(output));
    }

    //an engine gatto keeps goes by its folder's name, and a folder named llama anywhere else is somebody's own
    [Fact]
    public async Task Check5_AN_ENGINE_GATTO_KEEPS_GOES_BY_ITS_FOLDERS_NAME()
    {
        WriteGreenHome();
        var kept = Path.Combine(_home, "llama", "b123", "llama-server.exe");
        var own = Path.Combine(_home, "tools", "llama", "bin", "llama-server.exe");
        foreach (var exe in new[] { kept, own })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllText(exe, "");
        }
        WriteProfileEngine(kept);
        WriteModel("second-model", Port + 1, own);
        var output = new StringWriter();

        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal([$"✓ engines        {_llamaServerPath} · {own}, 1 profile · b123, 1 profile"], EngineRows(output));
    }

    //a second home can run the engines of the usual one, and they go by the same names there
    [Fact]
    public void Check5_AN_ENGINE_OF_THE_USUAL_HOME_KEEPS_ITS_NAME_IN_ANOTHER()
    {
        var usual = Path.Combine(Gatto.Core.Home.GattoHome.Usual(), "llama");

        Assert.Equal("b123", Doctor.EngineName(Path.Combine(usual, "b123", "llama-server.exe"), _home));
        var deeper = Path.Combine(usual, "b123", "bin", "llama-server.exe");
        Assert.Equal(deeper, Doctor.EngineName(deeper, _home));
    }

    //a failing engine names each profile on it and each file to fix, in one row
    [Fact]
    public async Task Check5_A_failing_engine_names_each_profile_on_it_in_one_row()
    {
        WriteGreenHome();
        var missing = Path.Combine(_home, "engines", "gone", "llama-server.exe");
        WriteProfileEngine(missing);
        WriteModel("second-model", Port + 1, missing);
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var rows = EngineRows(output);
        Assert.Equal(2, rows.Count);
        Assert.Equal("✓ engines        " + _llamaServerPath, rows[0]);
        Assert.StartsWith($"✗ engine         {missing} does not exist\n", rows[1], StringComparison.Ordinal);
        Assert.Contains($"{Under}fix \"llama_server\" in " + Path.Combine("models", "second-model", "profile.json")
            + " and " + Path.Combine("models", "test-model", "profile.json") + " to point", rows[1], StringComparison.Ordinal);
    }

    //the global engine failing with a profile on it names gatto.json beside the profile, both files to fix
    [Fact]
    public async Task Check5_A_failing_global_engine_names_gatto_json_and_the_profiles_on_it()
    {
        WriteGreenHome();
        WriteProfileEngine(_llamaServerPath);
        File.Delete(_llamaServerPath);
        var output = new StringWriter();

        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var rows = EngineRows(output);
        Assert.Single(rows);
        Assert.StartsWith($"✗ engine         {_llamaServerPath} does not exist\n", rows[0], StringComparison.Ordinal);
        Assert.Contains("in gatto.json and " + Path.Combine("models", "test-model", "profile.json") + " to point", rows[0], StringComparison.Ordinal);
    }

    //the file outlives its last grant, so the row reads what it holds
    [Fact]
    public async Task THE_PERMISSIONS_ROW_COUNTS_WHAT_THE_FILE_HOLDS()
    {
        WriteGreenHome();
        var store = Gatto.Core.Loop.Permissions.PermissionStore.Load(_home, _cwd, out _);
        store.GrantShellPrefix("git status", persist: true);
        Assert.Equal("✓ permissions    some granted for this folder", Line((await Report()).Out, "permissions"));

        store.RevokeAt(0);
        Assert.True(File.Exists(Gatto.Core.Loop.Permissions.PermissionStore.PathFor(_home, _cwd)));
        Assert.Equal("✓ permissions    none granted for this folder", Line((await Report()).Out, "permissions"));

        store.SetWild(true, persist: true);
        Assert.Equal("✓ permissions    some granted for this folder", Line((await Report()).Out, "permissions"));

        store.SetWild(false, persist: true);   //a saved off grants nothing
        Assert.Equal("✓ permissions    none granted for this folder", Line((await Report()).Out, "permissions"));

        store.GrantAttachMany();
        Assert.Equal("✓ permissions    some granted for this folder", Line((await Report()).Out, "permissions"));
    }

    [Fact]
    public async Task Check6_CorruptPermissionsFile_FailsAlone_OtherChecksStayGreen()
    {
        WriteGreenHome();
        var store = Gatto.Core.Loop.Permissions.PermissionStore.PathFor(_home, _cwd);   //this folder's grants live in the home
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        File.WriteAllText(store, "{ not json");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(1, exit);
        var lines = Rows(output);
        Assert.Equal(13, lines.Count);

        var permLine = Line(output, "permissions");
        Assert.StartsWith("✗", permLine);
        Assert.Contains("unreadable", permLine);
        Assert.EndsWith($"\n{Under}fix or delete {store}", permLine);

        //one failure must never abort the other checks, so every other line stays green.
        foreach (var l in lines)
            if (l != permLine && !l.StartsWith("i "))
                Assert.StartsWith("✓", l);
    }

    //the context line must report the set that actually loads, since existence lines can each be true and still mislead

    [Fact]
    public async Task Check7_ReportsTheEffectiveSet_IncludingACompatPulledClaudeMd()
    {
        WriteGreenHome();
        //the config leaves compat false by default, the project's settings file sets it true, and CLAUDE.md is what loads
        Support.ProjectFile.Set(_cwd, """{"context_files":{"compat":true}}""");
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        //the home layer joins first and cwd is already in the prefix, so the line shows the arrow then the file
        Assert.Contains("→ CLAUDE.md", line);
        //assert the rendered home token, since a check that the absolute path is absent could never fail
        Assert.Contains(HomeLayerToken(), line);
    }

    //the line must name the fallback it did not load, or an inert compat looks like a working one
    [Fact]
    public async Task Check7_NamesTheFallbackShadowedByAGattoMd_SoAnInertCompatIsVisible()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"context_files":{"compat":true}}""");
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# gatto context\n");
        File.WriteAllText(Path.Combine(_cwd, "CLAUDE.md"), "# claude context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        Assert.Contains("GATTO.md", line);        //names the file that loaded.
        Assert.Contains("shadowed", line);
        Assert.Contains("CLAUDE.md", line);
    }

    [Fact]
    public async Task Check7_SaysNothingAboutShadowing_WhenNoFallbackSitsBesideTheGattoMd()
    {
        //the note must stay silent in the ordinary case, or it becomes noise users learn to skip.
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# gatto context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.DoesNotContain("shadowed", Line(output, "context files"));
    }

    //the memory line must say what is in force and which file decided it. a project file in an ancestor directory can turn memory off and leave the store quiet

    [Fact]
    public async Task Memory_Enabled_ReportsTheFactCount()
    {
        WriteGreenHome();
        var dir = Path.Combine(_cwd, ".gatto", "memory");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.md"), "- one fact\n");
        File.WriteAllText(Path.Combine(dir, "b.md"), "- another\n");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "memory");
        Assert.Equal("✓ memory         2 facts · index budget 1700", line);
    }

    [Fact]
    public async Task Memory_DisabledByAProjectFile_SaysTheProjectDidIt()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"memory":{"enabled":false}}""");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "memory");
        Assert.Equal("✓ memory         disabled by the project · no facts are read or written", line);
    }

    [Fact]
    public async Task Memory_DisabledInGattoJson_SaysSo_NotBlamingAProjectFile()
    {
        //the config turns memory off here, so the line must not blame a project file that does not exist
        WriteGreenHome();
        //the config is written whole here, since a merge helper could produce invalid json and turn every assertion below into a load failure
        File.WriteAllText(Path.Combine(_home, "gatto.json"), $$"""
            {
              "endpoints": { "local": { "base_url": "http://127.0.0.1:{{Port}}" } },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "test-model" } },
              "llama_server": "{{_llamaServerPath.Replace("\\", "\\\\")}}",
              "memory": { "enabled": false }
            }
            """);

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "memory");
        Assert.Contains("disabled", line);
        Assert.Contains("in gatto.json", line);
        Assert.DoesNotContain("config.json", line);
    }

    [Fact]
    public async Task Check7_ReportsTheHomeLayer_WhenTheWalkFindsNothing()
    {
        WriteGreenHome();
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        Assert.Contains(HomeLayerToken(), line);
    }

    [Fact]
    public async Task Check7_ProjectFilesShortenAgainstCwd_AndListTheHomeLayerFirst()
    {
        //the line must stay unwrapped, and an absolute path would overflow the width, so files under cwd print relatively
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        //the project path prints relatively, with the arrow join before it as the second entry
        Assert.Contains("→ GATTO.md", line);
        Assert.DoesNotContain(Path.Combine(_cwd, "GATTO.md"), line);
        //the home file layers under the project file instead of being suppressed, so it is listed first
        Assert.Contains(HomeLayerToken(), line);
        Assert.True(line.IndexOf(HomeLayerToken(), StringComparison.Ordinal)
                  < line.IndexOf("→ GATTO.md", StringComparison.Ordinal),
            "the home layer prints first, in load order");
    }

    [Fact]
    public async Task Check7_HomeAncestorOfCwd_IsCountedOnceNotTwice()
    {
        //home can be an ancestor of the project directory, so the ascent and the home layer find one file. two loaded rather than three is the dedup oracle
        WriteGreenHome();
        var sub = Path.Combine(_home, "proj");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "GATTO.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        await doctor.RunAsync(_home, sub, output, CancellationToken.None);

        var line = Line(output, "context files");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(line, "→"));   //one arrow joins the home file and the project file
    }

    [Fact]
    public async Task Check7_HomeLayerOff_WithNoProjectFile_IsACheckAndNamesTheKey()
    {
        //with no project file, turning the home layer off is an explicit choice, and doctor flags only what is wrong
        WriteGreenHome();
        var gattoJson = Path.Combine(_home, "gatto.json");
        File.WriteAllText(gattoJson,
            File.ReadAllText(gattoJson).TrimEnd().TrimEnd('}')
            + ",\n  \"context_files\": { \"home\": false }\n}");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        Assert.Contains("context_files.home is false", line);   //the line must name the responsible key itself.
        Assert.Contains("set home back to true", line);
        Assert.DoesNotContain("first run writes the default", line);
    }

    //an empty context set is normal on a fresh install and must pass, while a home layer turned off still fails
    [Fact]
    public async Task Check7_NoContextFiles_PassesAndSaysHowToWriteOne()
    {
        WriteGreenHome();
        File.Delete(Path.Combine(_home, "GATTO.md"));
        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.StartsWith("✓", line);
        Assert.Contains("/init", line);
        //pin the absence of the first-run advice, so it cannot come back here
        Assert.DoesNotContain("first run writes the default", line);
    }

    //the project's file as a row names it, by the folder it was run in
    private static readonly string ProjectFileRow = Path.Combine(".gatto", "config.json");

    private async Task<(int Exit, StringWriter Out)> Report()
    {
        var output = new StringWriter { NewLine = "\n" };
        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);
        return (exit, output);
    }

    [Fact]
    public async Task THE_PROJECT_ROW_SAYS_WHAT_THE_FILE_SETS_AND_LOOKS_IN_NO_PARENT()
    {
        WriteGreenHome();
        var (_, none) = await Report();
        Assert.Equal($"✓ project        no custom settings ({ProjectFileRow} not found)", Line(none, "project"));

        Support.ProjectFile.Set(_cwd, "{}");
        var (_, empty) = await Report();
        Assert.Equal("✓ project        sets nothing", Line(empty, "project"));

        Support.ProjectFile.Set(_cwd, """{"sandbox":{"enabled":true},"theme":"dark"}""");
        var (exit, two) = await Report();
        Assert.Equal(0, exit);
        Assert.Equal("✓ project        sets theme, sandbox.enabled", Line(two, "project"));

        var below = Directory.CreateDirectory(Path.Combine(_cwd, "sub")).FullName;
        var output = new StringWriter { NewLine = "\n" };
        await NewDoctor(HealthyClient()).RunAsync(_home, below, output, CancellationToken.None);
        Assert.Equal($"✓ project        no custom settings ({ProjectFileRow} not found)", Line(output, "project"));
    }

    //a launch here would stop on this file, so the two rows on values it may set answer nothing, and no other row is touched
    [Fact]
    public async Task A_PROJECT_FILE_THAT_IS_WRONG_IS_A_FAULT_AND_THE_ROWS_IT_COULD_CHANGE_SAY_SO()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"bogus\u001b[2J":true}""");

        var (exit, output) = await Report();

        Assert.Equal(1, exit);
        var line = Line(output, "project");
        Assert.StartsWith($"✗ project        unknown key in {ProjectFileRow} settings: bogus", line);
        Assert.EndsWith($"\n{Under}fix {ProjectFileRow}", line);
        Assert.DoesNotContain('\u001b', line);
        foreach (var row in new[] { "context files", "memory" })
            Assert.Equal($"· {row,-13}  not checked, the project's file is refused", Line(output, row));
        Assert.Equal(["project"], Failing(output, GlyphSet.Unicode));
    }

    //memory off in the home stays off however the project's file is mended, so the row has its answer and names the file to edit
    [Fact]
    public async Task A_WRONG_PROJECT_FILE_DOES_NOT_HIDE_THAT_THE_HOME_TURNED_MEMORY_OFF()
    {
        WriteGreenHome();
        var config = Path.Combine(_home, "gatto.json");
        File.WriteAllText(config, File.ReadAllText(config).TrimEnd().TrimEnd('}') + ",\"memory\":{\"enabled\":false}}");
        Support.ProjectFile.Set(_cwd, """{"memory":{"enabled":true}}""");

        var (exit, output) = await Report();

        Assert.Equal(1, exit);
        Assert.Equal(["project"], Failing(output, GlyphSet.Unicode));
        Assert.StartsWith("· context files  not checked", Line(output, "context files"));
        Assert.Contains("in gatto.json", Line(output, "memory"));
    }

    //the launch goes on without a file it cannot read, so the rows say the home's values and the file's own row is the fault
    [WindowsFact]
    public async Task A_PROJECT_FILE_THAT_CANNOT_BE_READ_IS_NEVER_NONE_HERE()
    {
        WriteGreenHome();
        var path = Support.ProjectFile.Set(_cwd, """{"memory":{"enabled":false}}""");

        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var (exit, output) = await Report();

        Assert.Equal(1, exit);
        var line = Line(output, "project");
        Assert.StartsWith("✗ project        could not be read (", line);
        Assert.EndsWith($"), its settings are not used\n{Under}fix {ProjectFileRow}", line);
        Assert.StartsWith("✓ memory         0 facts", Line(output, "memory"));
    }

    //a row that says which file to edit names the one that holds the value, and a set budget says who set it
    [Fact]
    public async Task THE_HOME_LAYER_AND_THE_INDEX_BUDGET_NAME_THE_FILE_THAT_SET_THEM()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"context_files":{"home":false},"memory":{"index_budget":2500}}""");

        var (_, output) = await Report();

        Assert.Contains($"or set home back to true in {ProjectFileRow}", Line(output, "context files"));
        Assert.EndsWith("index budget 2500, set by the project", Line(output, "memory"));

        Support.ProjectFile.Set(_cwd, "{}");
        AddToHome("\"context_files\":{\"home\":false},\"memory\":{\"index_budget\":2500}");
        var (_, home) = await Report();
        Assert.Contains("or set home back to true in gatto.json", Line(home, "context files"));
        Assert.EndsWith("index budget 2500, set by gatto.json", Line(home, "memory"));
    }

    private void AddToHome(string keys)
    {
        var path = Path.Combine(_home, "gatto.json");
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd().TrimEnd('}') + $",{keys}}}");
    }

    [Fact]
    public async Task CloudOnlyConfig_NoLocalEndpoint_Check1SkipsAndStaysGreen()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"cloudy":{"base_url":"https://example.invalid"}},"default_endpoint":"cloudy","glyphs":"unicode"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), """{"model":"gpt-x"}""");
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "# GATTO.md\n");

        //the reachability check probes the cloud endpoint as well, so the fake answers an OpenAI-shaped list. a bodyless 200 would read as something else owning the port
        var handler = new FakeHandler { Respond = req =>
            req.RequestUri!.AbsolutePath.EndsWith("/v1/models")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) };
        var doctor = NewDoctor(new HttpClient(handler));
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "server");
        Assert.StartsWith("✓", line);
        Assert.Contains("skipped", line);
        Assert.Contains("cloud-only", line);
        Assert.Equal("✓ endpoints      cloudy, 0 models", Line(output, "endpoints"));
    }

    [Fact]
    public async Task Doctor_notes_a_model_living_in_Downloads_as_info_not_failure()
    {
        WriteGreenHome();

        //the fixture asks the same DownloadsDir that doctor asks, since a hard-coded profile path fails when Downloads is relocated
        var dl = Gatto.Core.Acquire.ModelLocation.DownloadsDir;
        var modelDir = Path.Combine(_home, "models", "test-model");
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""{"files":[{"path":"{{Path.Combine(dl, "model.gguf").Replace("\\", "\\\\")}}","active":true}],"port":{{Port}},"context":8192}""");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "downloads");
        Assert.StartsWith("i ", line);            //the line is info rather than a pass or a failure
    }

    //a silent veto gets an info row, and its whole content is who vetoed it
    [Fact]
    public async Task Doctor_says_the_project_vetoed_auto_compaction()
    {
        WriteGreenHome();
        Support.ProjectFile.Set(_cwd, """{"auto_compact":false}""");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal("i auto-compact   disabled by the project · long sessions will elide instead", Line(output, "auto-compact"));
    }

    //a project's number holds over the home's off, so the row says it whether the home armed or not
    [Theory]
    [InlineData("false")]
    [InlineData("0.9")]
    public async Task THE_PROJECT_NUMBER_FOR_AUTO_COMPACTION_IS_SAID(string home)
    {
        WriteGreenHome();
        AddToHome($"\"auto_compact\":{home}");
        Support.ProjectFile.Set(_cwd, """{"auto_compact":0.6}""");

        var (_, output) = await Report();

        Assert.Equal("i auto-compact   60%, set by the project", Line(output, "auto-compact"));
    }

    [Fact]
    public async Task Doctor_says_nothing_about_auto_compaction_when_no_project_file_vetoes_it()
    {
        //silence is the overwhelming majority case, since a report that comments on every unchanged setting stops being read
        WriteGreenHome();

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.DoesNotContain("auto-compact", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_says_nothing_when_the_HOME_config_turned_auto_compaction_off()
    {
        //home's own auto_compact setting sits in the file the user edited, so a line about it would only add noise
        WriteGreenHome();
        var configPath = Path.Combine(_home, "gatto.json");
        var config = File.ReadAllText(configPath).TrimEnd().TrimEnd('}');
        File.WriteAllText(configPath, config + ",\"auto_compact\":false}");
        Support.ProjectFile.Set(_cwd, """{"auto_compact":false}""");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        //prove the edited gatto.json still loads, since a broken config would suppress the line for another reason and the test would assert nothing
        Assert.StartsWith("✓", Line(output, "gatto.json"));

        Assert.DoesNotContain("auto-compact", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_ignores_a_Downloads_sibling_directory()
    {
        WriteGreenHome();
        var dlSibling = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads-old");
        var modelDir = Path.Combine(_home, "models", "test-model");
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""{"files":[{"path":"{{Path.Combine(dlSibling, "model.gguf").Replace("\\", "\\\\")}}","active":true}],"port":{{Port}},"context":8192}""");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.DoesNotContain("can be set to clean", output.ToString());   //a prefix match would read Downloads-old as the Downloads folder and show a false cleanup hint
    }

    [Fact]
    public async Task Doctor_reports_a_running_managed_server_as_info_and_stays_green()
    {
        WriteGreenHome();
        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            runningServers: () => [new Gatto.Roles.Serve.RunningInfo("test-model", Port, DateTime.UtcNow.AddHours(-2).ToString("o"))]);
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);                    //the running-server line is info, so doctor still exits zero.
        var line = Line(output, "running");
        Assert.StartsWith("i ", line);
        Assert.Contains("test-model", line);
        Assert.Contains("serve stop", line);
    }

    //one info row per server in the order read, each naming the stop that ejects it
    [Fact]
    public async Task Doctor_reports_each_running_server_on_its_own_row()
    {
        WriteGreenHome();
        var started = DateTime.UtcNow.AddHours(-2).ToString("o");
        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            runningServers: () => [new("test-model", Port, started), new("other-model", Port + 1, started)]);
        var output = new StringWriter();

        Assert.Equal(0, await doctor.RunAsync(_home, _cwd, output, CancellationToken.None));

        var rows = Rows(output).Where(l => l.StartsWith("i running ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.StartsWith("i ", r));
        Assert.Contains($"test-model (port {Port}, started", rows[0], StringComparison.Ordinal);
        Assert.EndsWith("gatto serve stop test-model to eject", rows[0], StringComparison.Ordinal);
        Assert.Contains($"other-model (port {Port + 1}, started", rows[1], StringComparison.Ordinal);
        Assert.EndsWith("gatto serve stop other-model to eject", rows[1], StringComparison.Ordinal);
    }

    //price all three shard files, and go through Line() so a missing row fails before the size check
    [Fact]
    public async Task Doctor_prices_a_running_shard_set_as_the_WHOLE_model()
    {
        WriteGreenHome();

        var modelDir = Path.Combine(_home, "models", "test-model");
        var one = Path.Combine(_home, "m-00001-of-00003.gguf");
        foreach (var (name, bytes) in new (string, long)[]
                 {
                     ("m-00001-of-00003.gguf", 10_000_000),
                     ("m-00002-of-00003.gguf", 100_000_000),
                     ("m-00003-of-00003.gguf", 100_000_000),
                 })
        {
            using var fs = File.Create(Path.Combine(_home, name));
            fs.SetLength(bytes);
        }
        File.WriteAllText(Path.Combine(modelDir, "profile.json"),
            $$"""{"files":[{"path":"{{one.Replace("\\", "\\\\")}}","active":true}],"port":{{Port}},"context":8192}""");

        var doctor = new Doctor(HealthyClient(),
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            runningServers: () => [new Gatto.Roles.Serve.RunningInfo("test-model", Port, DateTime.UtcNow.AddHours(-2).ToString("o"))]);
        var output = new StringWriter();

        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        var line = Line(output, "running");
        Assert.Contains("~0.2 GB", line, StringComparison.Ordinal);
        Assert.DoesNotContain("<0.1 GB", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_says_nothing_about_servers_when_none_is_running()
    {
        WriteGreenHome();
        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);
        Assert.DoesNotContain("i running ", output.ToString());
    }

    //several servers run at once, so two roles on two ports need no note
    [Fact]
    public async Task No_row_says_one_at_a_time_for_two_roles_on_two_ports()
    {
        WriteGreenHome();
        var model2 = Path.Combine(_home, "models", "test-model2");
        Directory.CreateDirectory(model2);
        File.WriteAllText(Path.Combine(model2, "profile.json"),
            $$"""{"files":[{"path":"{{_modelPath.Replace("\\", "\\\\")}}","active":true}],"port":1236,"context":8192}""");
        File.WriteAllText(Path.Combine(_home, "roles", "oracle.json"), """{"model":"test-model2"}""");

        var output = new StringWriter();
        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("one at a time", output.ToString(), StringComparison.Ordinal);
    }

    private async Task<(int Exit, string Text)> RunDoctorOn(string configJson, HttpClient client)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), configJson);
        var output = new StringWriter();
        var exit = await NewDoctor(client).RunAsync(_home, _cwd, output, CancellationToken.None);
        return (exit, output.ToString());
    }

    private const string ServerEndpointConfig = """
        {"endpoints":{"server":{"base_url":"http://127.0.0.1:59999","context":4096}},
         "defaults":{"server":{"model":"m"}},"default_endpoint":"server"}
        """;

    [Fact]
    public async Task Doctor_reports_nonlocal_endpoint_unreachable_when_nothing_listens()
    {
        var handler = new FakeHandler { Respond = _ => throw new HttpRequestException("refused") };
        var (exit, text) = await RunDoctorOn(ServerEndpointConfig, new HttpClient(handler));
        Assert.Contains("server not running", text);
        Assert.Equal(1, exit);
    }

    //a second server of the user's own that is off is no fault, unless a launch needs it, it is on another machine, or it failed another way
    [Theory]
    [InlineData("http://127.0.0.1:59999", "local", null, true, true)]
    [InlineData("http://localhost:59999", "local", null, true, true)]
    [InlineData("http://127.0.0.1:59999", "second", null, true, false)]
    [InlineData("http://127.0.0.1:59999", "local", "writer", true, false)]
    [InlineData("https://models.example.com", "local", null, true, false)]
    [InlineData("http://127.0.0.1:59999", "local", null, false, false)]
    public async Task A_SECOND_SERVER_THAT_IS_OFF_IS_INFORMATION(string at, string defaultEndpoint, string? defaultRole, bool refused, bool quiet)
    {
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "roles", "writer.json"), """{"endpoint":"second","model":"m"}""");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(_home, "gatto.json")))!;
        config["endpoints"]!["second"] = new System.Text.Json.Nodes.JsonObject { ["base_url"] = at, ["context"] = 4096 };
        config["defaults"]!["second"] = new System.Text.Json.Nodes.JsonObject { ["model"] = "m" };
        config["default_endpoint"] = defaultEndpoint;
        if (defaultRole is not null) config["default_role"] = defaultRole;
        File.WriteAllText(Path.Combine(_home, "gatto.json"), config.ToJsonString());
        var output = new StringWriter { NewLine = "\n" };

        await NewDoctor(refused ? RefusingClient() : UnreachableClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        if (quiet) Assert.Equal("i second         not running", Line(output, "second"));
        else Assert.StartsWith("✗ endpoint       second · ", Line(output, "endpoint"));
    }

    [Fact]
    public async Task Doctor_names_a_squatter_when_http_answers_but_is_not_openai_shaped()
    {
        var handler = new FakeHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("<html>hi</html>") } };
        var (_, text) = await RunDoctorOn(ServerEndpointConfig, new HttpClient(handler));
        Assert.Contains("something else owns this port", text);   //an html body means something else owns the port, so don't read it as an auth failure
    }

    [Fact]
    public async Task Doctor_names_auth_shape_and_the_wrong_port_possibility()
    {
        var handler = new FakeHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var (_, text) = await RunDoctorOn(ServerEndpointConfig, new HttpClient(handler));
        Assert.Contains("auth", text);
        Assert.Contains("wrong port", text);              //the message must name both possibilities: an auth problem, or a port that is not gatto's server.
    }

    [Fact]
    public async Task Doctor_names_the_first_run_fix_when_no_model_is_configured()
    {
        //name the missing saved model as the first-run fix, and don't report the empty role file as a schema error
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """
            {"endpoints":{"local":{"base_url":"http://127.0.0.1:1235"}},"default_endpoint":"local"}
            """);
        var rolesDir = Path.Combine(_home, "roles");
        Directory.CreateDirectory(rolesDir);
        File.WriteAllText(Path.Combine(rolesDir, "generalist.json"), "{}");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();
        await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        var text = output.ToString();
        Assert.Contains("defaults.local.model", text);
        Assert.DoesNotContain("\"model\" is required and \"model\" must be absent", text);
    }

    //the tint marks the verdict, so only the glyph takes it and the line text keeps the terminal foreground (no theme, no escape codes)

    private static Theme RichTheme() => new(new TermCaps(Rich: true, TrueColor: true));

    private static Doctor NewThemedDoctor(
        HttpClient http, Theme theme, Func<IReadOnlyList<Gatto.Roles.Serve.RunningInfo>>? runningServers = null) =>
        new(http,
            probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"),
            runningServers: runningServers,
            theme: theme);

    [Fact]
    public async Task Doctor_paints_the_pass_glyph_with_the_ok_token()
    {
        WriteGreenHome();
        var theme = RichTheme();
        var output = new StringWriter();

        await NewThemedDoctor(HealthyClient(), theme).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Contains(theme.Paint("✓", Theme.Ok), output.ToString());
    }

    [Fact]
    public async Task Doctor_paints_the_fail_glyph_with_the_err_token()
    {
        WriteGreenHome();
        var theme = RichTheme();
        var output = new StringWriter();

        //the unreachable server is the only ✗ in an otherwise green home, so the painted ✗ must be there
        await NewThemedDoctor(UnreachableClient(), theme).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Contains(theme.Paint("✗", Theme.Err), output.ToString());
    }

    [Fact]
    public async Task Doctor_dims_the_info_prefix()
    {
        WriteGreenHome();
        var theme = RichTheme();
        var output = new StringWriter();

        await NewThemedDoctor(HealthyClient(), theme,
                runningServers: () => [new Gatto.Roles.Serve.RunningInfo(
                    "test-model", Port, DateTime.UtcNow.AddHours(-2).ToString("o"))])
            .RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Contains(theme.Paint("i", Theme.Dim), output.ToString());
    }

    //a captured writer must never receive an escape code, so output stays byte-for-byte plain until a theme is armed.
    [Fact]
    public async Task Doctor_emits_no_escape_codes_when_no_theme_is_armed()
    {
        WriteGreenHome();
        var output = new StringWriter();

        await NewDoctor(HealthyClient()).RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.DoesNotContain('\x1b', output.ToString());
    }

    //match the trailing path (the temp dir name plus GATTO.md), which survives either collapse and can't come from a project file
    private string HomeLayerToken() =>
        Path.GetFileName(_home) + Path.DirectorySeparatorChar + "GATTO.md";

    //builds a doctor whose binary probe reports ClassicServer, the green-home default. a probe test passes its own fake
    private static Doctor NewDoctor(HttpClient http) =>
        new(http, probeBinary: _ => new ProbeResult(ProbeShape.ClassicServer, "version: 10076 (fake)"));

    //where a row's text starts, and every line under it
    private static readonly string Under = new(' ', 17);

    //each row with the lines under it, without the line that names the two folders
    private static List<string> Rows(StringWriter output)
    {
        var rows = new List<string>();
        foreach (var line in output.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Skip(1).Where(l => l.Length > 0))
            if (line.StartsWith(Under, StringComparison.Ordinal)) rows[^1] += "\n" + line;
            else rows.Add(line);
        return rows;
    }

    //the row a name stands on in the column
    private static string Line(StringWriter output, string name)
    {
        var row = Rows(output).FirstOrDefault(r => r[2..].StartsWith($"{name,-13}  ", StringComparison.Ordinal));
        Assert.True(row is not null, $"no row named '{name}' in:\n{output}");
        return row!;
    }

    private static List<string> Failing(StringWriter output, GlyphSet g) =>
        [.. Rows(output).Where(r => r.StartsWith(g.Bad + " ", StringComparison.Ordinal)).Select(r => r.Substring(2, 13).TrimEnd())];

    [Fact]
    public async Task UpdateLine_IsAnINFO_line_never_a_cross_even_when_github_is_unreachable()
    {
        //an update line is info, so neither an old release nor an unreachable GitHub can turn doctor red
        WriteGreenHome();
        var unreachable = new Doctor(HealthyClient(), checkUpdate: _ => Task.FromResult<UpdateState?>(null));
        var behind = new Doctor(HealthyClient(),
            checkUpdate: _ => Task.FromResult<UpdateState?>(new UpdateState(DateTimeOffset.Now, "v99.0.0", false)));

        var outA = new StringWriter();
        await unreachable.RunAsync(_home, _home, outA, default);
        var outB = new StringWriter();
        await behind.RunAsync(_home, _home, outB, default);

        Assert.Contains("couldn't reach GitHub", outA.ToString(), StringComparison.Ordinal);
        Assert.Contains("v99.0.0", outB.ToString(), StringComparison.Ordinal);
        foreach (var text in new[] { outA.ToString(), outB.ToString() })
            Assert.Contains("i updates ", text, StringComparison.Ordinal);
    }

    //a build ahead of the release says so in an info line (no setup fault, and the latest-release claim would be false)
    [Fact]
    public async Task UpdateLine_SAYS_WHEN_THIS_BUILD_IS_AHEAD_OF_THE_RELEASE()
    {
        WriteGreenHome();
        //the release is older than this build, the state every dev build and pre-release tag sees
        var ahead = new Doctor(HealthyClient(),
            checkUpdate: _ => Task.FromResult<UpdateState?>(new UpdateState(DateTimeOffset.Now, "v0.0.1", false)));
        var output = new StringWriter();

        await ahead.RunAsync(_home, _home, output, default);

        var line = Line(output, "updates");
        Assert.Contains("this build is ahead of the latest release, v0.0.1", line, StringComparison.Ordinal);
        //name the false claim in the negative assertion, so it cannot silently return.
        Assert.DoesNotContain("you're on the latest release", line, StringComparison.Ordinal);
        Assert.DoesNotContain("✗", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoFetcher_NoUpdateLine_which_is_what_keeps_this_suite_hermetic()
    {
        //no fetcher means no network call, so a test that passes none stays hermetic
        WriteGreenHome();
        var output = new StringWriter();

        await new Doctor(HealthyClient()).RunAsync(_home, _home, output, default);

        Assert.DoesNotContain("updates", output.ToString(), StringComparison.Ordinal);
    }

    //drive the context switch with a real gatto.json (a stubbed config would leave the caller untested)
    [Fact]
    public async Task Check7_HomeLayerOff_InTheConfig_LeavesTheHomeFileOutOfTheSet()
    {
        WriteGreenHome();   //write the home file first, so the negative assertion has a real file to rule out.
        var llamaServerJson = _llamaServerPath.Replace("\\", "\\\\");
        File.WriteAllText(Path.Combine(_home, "gatto.json"), $$"""
            {
              "endpoints": { "local": { "base_url": "http://127.0.0.1:{{Port}}" } },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "test-model" } },
              "llama_server": "{{llamaServerJson}}",
              "context_files": { "home": false }
            }
            """);
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.DoesNotContain(HomeLayerToken(), line);   //the file exists on disk, yet the config switch excludes it from the set.
        Assert.Contains("home layer off", line);         //the report must name the switch that excluded the file.
    }

    [Fact]
    public async Task Check7_A_HOME_WITH_NO_GATTO_MD_IS_USUAL_AND_GETS_NO_NOTE()
    {
        //the row lists what loads, and a home without the file is a choice and no fault
        WriteGreenHome();
        File.Delete(Path.Combine(_home, "GATTO.md"));
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Equal("✓ context files  GATTO.md", line);
    }

    [Fact]
    public async Task Check7_UnreadableHomeFile_SaysNotReadable_NotThatItIsAbsent()
    {
        //a locked file must be reported as unreadable, so don't tell the user it's missing (they'd hunt the wrong problem)
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# project context\n");
        using var hold = new FileStream(Path.Combine(_home, "GATTO.md"),
            FileMode.Open, FileAccess.Read, FileShare.None);

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("not readable", line);
        Assert.DoesNotContain("no home GATTO.md", line);   //the absent-file sentence must not appear when the file exists but cannot be read.
    }

    [Fact]
    public async Task Check7_CommentOnlyAncestorFile_IsNamed_RatherThanDroppedSilently()
    {
        //an ancestor's file the strip empties loads nothing, and doctor names it so a user is not left wondering where the notes went
        WriteGreenHome();
        var child = Path.Combine(_cwd, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "<!-- notes for later -->\n");
        File.WriteAllText(Path.Combine(child, "GATTO.md"), "# child context\n");

        var output = new StringWriter();
        var exit = await NewDoctor(HealthyClient()).RunAsync(_home, child, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("is comment-only", line, StringComparison.Ordinal);
    }

    //a home folder above cwd is named once, by the home note, and not again as an ancestor
    [Fact]
    public async Task Check7_CommentOnlyHomeFileAboveCwd_IsNamedOnce()
    {
        WriteGreenHome();
        var project = Path.Combine(_home, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "<!-- notes for later -->\n");
        File.WriteAllText(Path.Combine(project, "GATTO.md"), "# project context\n");

        var output = new StringWriter();
        await NewDoctor(HealthyClient()).RunAsync(_home, project, output, CancellationToken.None);

        var line = Line(output, "context files");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(line, "comment-only"));
    }

    [Fact]
    public async Task Check7_CommentOnlyHomeFile_SaysSo_RatherThanGoingSilent()
    {
        //comment stripping leaves the file empty, so the report names it comment-only, or it looks loaded when it isn't
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "<!-- notes to myself -->\n");
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "# project context\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.EndsWith("GATTO.md · home GATTO.md is comment-only", line);
    }

    [Fact]
    public async Task Check7_EmptyWalk_CommentOnlyHomeFile_DoesNotClaimTheFileIsAbsent()
    {
        //the empty-result branch must not report the dropped file as absent
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_home, "GATTO.md"), "<!-- only notes -->\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("the home GATTO.md is comment-only", line);
        Assert.DoesNotContain("no GATTO.md in", line);   //never report an existing file as missing, the reader would hunt the wrong problem
    }

    [Fact]
    public async Task Check7_EmptyWalk_UnreadableHomeFile_SaysSoAndOffersThePermissionFix()
    {
        WriteGreenHome();
        using var hold = new FileStream(Path.Combine(_home, "GATTO.md"),
            FileMode.Open, FileAccess.Read, FileShare.None);

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("not readable", line);
        Assert.Contains("permissions", line);            //every check's line ends in a fix the user can perform, so permissions appears here
        Assert.DoesNotContain("no GATTO.md in", line);
    }

    [Fact]
    public async Task Check7_CommentOnlyFileInCwd_IsNamed_NotSilentlyDropped()
    {
        //the user just wrote this file, so name it instead of dropping it in silence
        WriteGreenHome();
        File.WriteAllText(Path.Combine(_cwd, "GATTO.md"), "<!-- todo: write this -->\n");

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("GATTO.md here is comment-only", line);
    }

    [Fact]
    public async Task Check7_UnreadableFileInCwd_IsNamed_NotSilentlyDropped()
    {
        WriteGreenHome();
        var here = Path.Combine(_cwd, "GATTO.md");
        File.WriteAllText(here, "# project context\n");
        using var hold = new FileStream(here, FileMode.Open, FileAccess.Read, FileShare.None);

        var doctor = NewDoctor(HealthyClient());
        var output = new StringWriter();

        var exit = await doctor.RunAsync(_home, _cwd, output, CancellationToken.None);

        Assert.Equal(0, exit);
        var line = Line(output, "context files");
        Assert.Contains("GATTO.md here is not readable", line);
    }

}
