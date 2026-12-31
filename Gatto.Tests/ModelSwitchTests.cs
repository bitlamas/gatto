using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Roles;
using Gatto.Roles.Models;

namespace Gatto.Tests;

public class ModelSwitchTests : IDisposable
{
    //a loopback endpoint gatto does not serve and that lists no models is refused here, so no change to a gate above reaches the serve machinery. a cloud one switches by name
    [Theory]
    [InlineData(true, false, false, SwitchRoute.Serve)]
    [InlineData(true, true, false, SwitchRoute.Serve)]
    [InlineData(false, true, false, SwitchRoute.ByName)]
    [InlineData(false, false, false, SwitchRoute.Refuse)]
    [InlineData(false, false, true, SwitchRoute.ByName)]
    [InlineData(false, true, true, SwitchRoute.ByName)]
    internal void The_switch_route(bool servedHere, bool listed, bool cloud, SwitchRoute expected) =>
        Assert.Equal(expected, ModelSwitch.RouteOf(servedHere, listed, cloud));

    private readonly string _home = Directory.CreateTempSubdirectory("gatto-ms-home-").FullName;
    private readonly string _modelsDir = Directory.CreateTempSubdirectory("gatto-ms-models-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
        try { Directory.Delete(_modelsDir, recursive: true); } catch { }
    }

    private void CreateModel(string modelId, string modelPath = "model.gguf", int port = 1235, int context = 4096)
    {
        var modelDir = Path.Combine(_modelsDir, modelId);
        Directory.CreateDirectory(modelDir);

        var profileJson = $$"""
            {
              "files": [{ "path": "{{modelPath.Replace("\\", "\\\\")}}", "active": true }],
              "port": {{port}},
              "context": {{context}}
            }
            """;
        File.WriteAllText(Path.Combine(modelDir, "profile.json"), profileJson);
    }

    private void CreateGattoJson(string defaultModel = "qwen3.6-35b")
    {
        var json = $$"""
            {
              "endpoints": {
                "local": {
                  "base_url": "http://127.0.0.1:1235"
                }
              },
              "default_endpoint": "local",
              "defaults": { "local": { "model": "{{defaultModel}}" } }
            }
            """;
        File.WriteAllText(Path.Combine(_home, "gatto.json"), json);
    }

    private RoleFile MinimalRole()
        => new("test", "qwen3.6-35b", null, Array.Empty<string>(), false, null, ThinkingLevel.Medium, null, null, 10, true, null, null, null, null);

    //deciding and persisting are separate steps, with the serving change between them. a write failure belongs to Persist, and the nothing-changed claim to Decide

    [Fact]
    public void Persist_CorruptGattoJson_ReportsTheFailureWithoutAStackTrace()
    {
        CreateModel("qwen3.6-35b");
        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{not valid json");

        var problem = ModelSwitch.Persist(_home, "local", null, "qwen3.6-35b");

        Assert.NotNull(problem);
        Assert.Contains("persist", problem);
        Assert.DoesNotContain("Exception", problem);   //the failure reads as a sentence, with no exception text in it
    }

    [Fact]
    public void Persist_MissingGattoJson_ReportsTheFailureWithoutAStackTrace()
    {
        CreateModel("qwen3.6-35b");
        File.Delete(Path.Combine(_home, "gatto.json"));

        var problem = ModelSwitch.Persist(_home, "local", null, "qwen3.6-35b");

        Assert.NotNull(problem);
        Assert.Contains("persist", problem);
        Assert.DoesNotContain("Exception", problem);
    }

    [Fact]
    public void Decide_TOUCHES_NOTHING_ON_DISK_so_the_caller_can_change_serving_first()
    {
        //deciding writes nothing, the caller can still change the server before the write
        CreateModel("qwen3.6-35b");
        var configPath = Path.Combine(_home, "gatto.json");
        //the home has no gatto.json, and deciding must leave it that way
        Assert.False(File.Exists(configPath));

        var outcome = ModelSwitch.Decide(_modelsDir, _home, "qwen3.6-35b", MinimalRole(),
            Array.Empty<(string, string)>(), null, "http://127.0.0.1:1235", sessionId: null, guideLine: null);

        Assert.True(outcome.Success);
        Assert.False(File.Exists(configPath));
    }

    //a switch rebuilds the whole prompt, the first line names the model switched to and the session stays the one in hand
    [Fact]
    public void A_SWITCH_RECOMPOSES_THE_FIRST_LINE_FOR_THE_NEW_MODEL()
    {
        CreateModel("qwen3.6-35b");
        var outcome = ModelSwitch.Decide(_modelsDir, _home, "qwen3.6-35b", MinimalRole(),
            Array.Empty<(string, string)>(), null, "http://127.0.0.1:1235", sessionId: "6f1c2a3b-0000-4000-8000-000000000001", guideLine: "THE GUIDE", cwd: @"C:\proj");
        Assert.Contains("THE GUIDE", outcome.SystemText, StringComparison.Ordinal);   //the seat's line about the guide comes along

        Assert.True(outcome.Success);
        Assert.StartsWith("You are qwen3.6-35b, running through gatto, a local agent harness, on ", outcome.SystemText, StringComparison.Ordinal);
        Assert.EndsWith("This is session 6f1c2a3b-0000-4000-8000-000000000001.", outcome.SystemText, StringComparison.Ordinal);
        Assert.DoesNotContain("Model:", outcome.SystemText, StringComparison.Ordinal);
    }

    //a by-folder switch once composed with no policy block, so the line left the prompt until the next /role or /new
    [Fact]
    public void A_SWITCH_KEEPS_THE_POLICY_LINES_IT_IS_HANDED()
    {
        CreateModel("qwen3.6-35b");
        var outcome = ModelSwitch.Decide(_modelsDir, _home, "qwen3.6-35b", MinimalRole(),
            Array.Empty<(string, string)>(), null, "http://127.0.0.1:1235", sessionId: null, guideLine: null,
            policyLines: [("ask_user", "stop and ask when a choice is the user's")]);

        Assert.True(outcome.Success);
        Assert.Contains("stop and ask when a choice is the user's", outcome.SystemText, StringComparison.Ordinal);
    }

    //the list is cut at the window of the model switched to, which Decide hands the cut, never the outgoing one's
    [Fact]
    public void A_SWITCH_CUTS_THE_SKILLS_AT_THE_NEW_MODELS_WINDOW()
    {
        CreateModel("qwen3.6-35b");
        int? window = null;
        var outcome = ModelSwitch.Decide(_modelsDir, _home, "qwen3.6-35b", MinimalRole(),
            Array.Empty<(string, string)>(), null, "http://127.0.0.1:1235", sessionId: null, guideLine: null,
            cutSkills: m =>
            {
                window = m.Profile.Context;
                return ([new Gatto.Core.Skills.SkillRow("deploy", "ship it", @"C:\h\skills\deploy\SKILL.md")], 2);
            });

        Assert.True(outcome.Success);
        Assert.Equal(outcome.Model!.Profile.Context, window);
        Assert.Contains("- deploy: ship it\n  C:\\h\\skills\\deploy\\SKILL.md\n[2 more skills are not listed here]", outcome.SystemText, StringComparison.Ordinal);
    }

    [Fact]
    public void DECIDE_ASKS_FOR_THE_BLOCKS_OF_THE_INCOMING_MODEL_AND_COMPOSES_THEM()
    {
        CreateModel("qwen3.6-35b");
        var asked = new List<string>();
        var outcome = ModelSwitch.Decide(_modelsDir, _home, "qwen3.6-35b", MinimalRole(),
            Array.Empty<(string, string)>(), null, "http://127.0.0.1:1235", sessionId: null, guideLine: null,
            contextBlocks: m => { asked.Add(m.Id); return [("notes", "NOTES BLOCK 3f1a")]; });

        Assert.True(outcome.Success);
        Assert.Equal(["qwen3.6-35b"], asked);
        Assert.Contains("NOTES BLOCK 3f1a", outcome.SystemText, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeProbe_UnknownLoadedFile_FallsBackToFileName()
    {
        CreateModel("qwen3.6-35b", "C:\\models\\qwen.gguf");
        var armedModel = Model.Load(_modelsDir, "qwen3.6-35b");

        var unknownPath = OsPath.Of("C:\\some\\other\\path\\mysterious-model-2.5-100b.gguf");
        var loaded = new LoadedModel(unknownPath, 4096);

        var mismatch = ModelSwitch.DescribeProbe(armedModel, loaded, _modelsDir);

        Assert.NotNull(mismatch);
        Assert.Equal("mysterious-model-2.5-100b", mismatch!.Value.Name);
        //the caller may offer /model {name} only when OnTheShelf is true
        Assert.False(mismatch.Value.OnTheShelf);
    }

    [Fact]
    public void DescribeProbe_KnownLoadedFile_ReturnsModelId()
    {
        CreateModel("qwen3.6-35b", "C:\\models\\qwen.gguf");
        CreateModel("gemma-4-26b", "C:\\models\\gemma.gguf");
        var armedModel = Model.Load(_modelsDir, "qwen3.6-35b");

        var loaded = new LoadedModel("C:\\models\\qwen.gguf", 4096);

        var mismatch = ModelSwitch.DescribeProbe(armedModel, loaded, _modelsDir);

        Assert.Null(mismatch);
    }

    [Fact]
    public void DescribeProbe_LoadedFileClaimedByOtherModel_UsesModelId()
    {
        CreateModel("qwen3.6-35b", "C:\\models\\qwen.gguf");
        CreateModel("gemma-4-26b", "C:\\models\\gemma.gguf");
        var armedModel = Model.Load(_modelsDir, "qwen3.6-35b");

        var loaded = new LoadedModel("C:\\models\\gemma.gguf", 4096);

        var mismatch = ModelSwitch.DescribeProbe(armedModel, loaded, _modelsDir);

        Assert.NotNull(mismatch);
        Assert.Equal("gemma-4-26b", mismatch!.Value.Name);
        //a shelf model claimed these weights, without this case a flag stuck at false still passes both tests
        Assert.True(mismatch.Value.OnTheShelf);
    }

    [Fact]
    public void DescribeProbe_NoLoadedModel_ReturnsNull()
    {
        CreateModel("qwen3.6-35b", "C:\\models\\qwen.gguf");
        var armedModel = Model.Load(_modelsDir, "qwen3.6-35b");

        var mismatch = ModelSwitch.DescribeProbe(armedModel, null, _modelsDir);

        //a server that named no model is unknown, which is not a mismatch
        Assert.Null(mismatch);
    }
}
