using System.Net;
using Gatto.Core.Client;
using Gatto.Core.Session;
using System.Text.Json;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

//the formatter is pure and fed a fabricated LoadedModel. the manager's tests at the end read planted records with a scripted health read and no live server
public class ServeStatusJsonTests
{
    //one up server's element, the shape every formatter test below reads
    private static JsonElement One(LoadedModel? loaded, string modelId, bool? matchesModel)
    {
        using var doc = JsonDocument.Parse(ServeStatusJson.Build([new(loaded, modelId, matchesModel, 1235, 4242, null, ServerState.Up)]));
        return doc.RootElement.GetProperty("servers")[0].Clone();
    }

    [Fact]
    public void Loaded_model_emits_all_known_fields()
    {
        var loaded = new LoadedModel(@"C:\models\gemma-4-26B-A4B-it-Q6_K.gguf", 131072);
        var root = One(loaded, "gemma-model", matchesModel: true);

        Assert.Equal(@"C:\models\gemma-4-26B-A4B-it-Q6_K.gguf", root.GetProperty("model_path").GetString());
        Assert.Equal(131072, root.GetProperty("n_ctx").GetInt32());
        Assert.Equal("gemma-model", root.GetProperty("model_id").GetString());
        Assert.True(root.GetProperty("matches_model").GetBoolean());
        Assert.Equal("Q6_K", root.GetProperty("quant").GetString());
    }

    [Fact]
    public void THE_WIRE_OBJECT_HAS_NO_KEY_LEFT_THAT_SAYS_PACK()
    {
        //assert the whole key set, a rename that stops halfway leaves the object speaking two vocabularies
        var loaded = new LoadedModel(@"C:\models\a-Q4_K_S.gguf", 8192);
        var names = One(loaded, "some-model", true).EnumerateObject().Select(p => p.Name).ToList();

        Assert.DoesNotContain(names, n => n.Contains("pack", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("model_id", names);
        Assert.Contains("matches_model", names);
        //the two keys do not collide, model_id names the setup and model_path the weights file
        Assert.Contains("model_path", names);
    }

    [Fact]
    public void Never_emits_n_gpu_layers_or_fallback()
    {
        var loaded = new LoadedModel(@"C:\models\a-Q4_K_S.gguf", 8192);
        var names = One(loaded, "p", matchesModel: false).EnumerateObject().Select(p => p.Name).ToList();

        Assert.DoesNotContain("n_gpu_layers", names);
        Assert.DoesNotContain("fallback", names);
        Assert.DoesNotContain("oom", names);
    }

    [Fact]
    public void Unparseable_filename_omits_quant_entirely()
    {
        var loaded = new LoadedModel(@"C:\models\my-custom-weights.gguf", 4096);
        Assert.False(One(loaded, "p", matchesModel: null).TryGetProperty("quant", out _));
    }

    [Fact]
    public void Null_loaded_model_nulls_model_path_n_ctx_and_omits_quant()
    {
        var root = One(null, "p", null);

        Assert.Equal(JsonValueKind.Null, root.GetProperty("model_path").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("n_ctx").ValueKind);
        Assert.False(root.TryGetProperty("quant", out _));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("matches_model").ValueKind);
    }

    [Fact]
    public void Null_n_ctx_on_a_known_model_stays_null_not_omitted()
    {
        var loaded = new LoadedModel(@"C:\m.gguf", null);
        Assert.Equal(JsonValueKind.Null, One(loaded, "p", matchesModel: true).GetProperty("n_ctx").ValueKind);
    }

    [Theory]
    [InlineData(@"C:\models\deepseek-v4-flash-IQ2_XXS.gguf", "IQ2_XXS")]
    [InlineData(@"C:\models\minimax-m2.7-reap-Q4_K_S.gguf", "Q4_K_S")]
    [InlineData(@"C:\models\model.Q8_0.gguf", "Q8_0")]
    [InlineData(@"C:\models\model-F16.gguf", "F16")]
    [InlineData(@"C:\models\model-bf16.gguf", "BF16")]
    public void Quant_parses_from_common_gguf_naming_conventions(string path, string expected)
    {
        var loaded = new LoadedModel(path, 4096);
        Assert.Equal(expected, One(loaded, "p", matchesModel: true).GetProperty("quant").GetString());
    }

    //nothing served is an empty list, and the version is said once, at the top
    [Fact]
    public void Nothing_served_is_an_empty_array_with_the_version_at_the_top()
    {
        using var doc = JsonDocument.Parse(ServeStatusJson.Build([]));

        Assert.Equal(["servers", "schema_version"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(0, doc.RootElement.GetProperty("servers").GetArrayLength());
        Assert.Equal(SessionStore.SchemaVersion, doc.RootElement.GetProperty("schema_version").GetInt32());
    }

    //each element holds the five probe keys and the record's four, a card or null, and no version of its own
    [Fact]
    public void Two_servers_are_two_elements_with_every_key()
    {
        using var doc = JsonDocument.Parse(ServeStatusJson.Build([
            new(new LoadedModel(@"C:\models\a-Q4_K_M.gguf", 8192), "a", true, 1235, 7001, "Invented Card A", ServerState.Up),
            new(new LoadedModel(@"C:\models\b-Q8_0.gguf", 4096), "b", false, 1236, 7002, null, ServerState.Up),
        ]));
        var servers = doc.RootElement.GetProperty("servers");

        Assert.Equal(2, servers.GetArrayLength());
        string[] keys = ["model_path", "n_ctx", "model_id", "matches_model", "quant", "port", "pid", "device", "state"];
        foreach (var s in servers.EnumerateArray())
            Assert.Equal(keys, s.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Invented Card A", servers[0].GetProperty("device").GetString());
        Assert.Equal(JsonValueKind.Null, servers[1].GetProperty("device").ValueKind);
        Assert.Equal(1236, servers[1].GetProperty("port").GetInt32());
        Assert.Equal(7002, servers[1].GetProperty("pid").GetInt32());
        Assert.Equal("up", servers[1].GetProperty("state").GetString());
        Assert.Single(doc.RootElement.EnumerateObject(), p => p.Name == "schema_version");
    }

    //answers every health read as still loading, so no request leaves the process
    private sealed class Loading : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class Live(int pid) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public void Kill() { }
    }

    //a dead record keeps its id and its port, a live one that does not answer is loading, and a record that does not parse is no element
    [Fact]
    public async Task A_dead_and_a_loading_server_are_elements_and_an_unreadable_record_is_left_out()
    {
        var home = Directory.CreateTempSubdirectory("gatto-status-json-").FullName;
        try
        {
            ServeRecords.Plant(home, "a", """{"pid":7001,"model":"a","port":1235,"started":"2026-07-09T00:00:00Z"}""");
            ServeRecords.Plant(home, "b", """{"pid":7002,"model":"b","port":1236,"started":"2026-07-09T00:00:00Z","device":"Invented Card B"}""");
            ServeRecords.Plant(home, "c", "{ not json");
            using var http = new HttpClient(new Loading()) { Timeout = Timeout.InfiniteTimeSpan };
            var mgr = new ServeManager(home, "", spawn: null, lookup: pid => pid == 7002 ? new Live(7002) : null, http: http,
                pollInterval: TimeSpan.FromMilliseconds(10), pollTimeout: TimeSpan.FromMilliseconds(30));
            var output = new StringWriter();

            Assert.Equal(0, await mgr.StatusJsonAsync(output, CancellationToken.None));

            using var doc = JsonDocument.Parse(output.ToString());
            var servers = doc.RootElement.GetProperty("servers");
            Assert.Equal(["a", "b"], servers.EnumerateArray().Select(s => s.GetProperty("model_id").GetString()));
            Assert.Equal("dead", servers[0].GetProperty("state").GetString());
            Assert.Equal(1235, servers[0].GetProperty("port").GetInt32());
            Assert.Equal(JsonValueKind.Null, servers[0].GetProperty("model_path").ValueKind);
            Assert.Equal("loading", servers[1].GetProperty("state").GetString());
            Assert.Equal("Invented Card B", servers[1].GetProperty("device").GetString());
            Assert.Equal(JsonValueKind.Null, servers[1].GetProperty("n_ctx").ValueKind);
        }
        finally { try { Directory.Delete(home, recursive: true); } catch { } }
    }
}
