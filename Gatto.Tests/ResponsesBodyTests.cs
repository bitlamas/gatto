using System.Text;
using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;

namespace Gatto.Tests;

public class ResponsesBodyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-respbody-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private static byte[] Png(byte seed) => new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, seed };

    private string WriteFile(string name, byte[] bytes)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private static string Raw(ChatRequest r, string? cacheKey = null) => ResponsesBody.Build(r, new ImageCache(), null, null, cacheKey);

    private static JsonElement Body(ChatRequest r, string? cacheKey = null) => JsonDocument.Parse(Raw(r, cacheKey)).RootElement.Clone();

    private static ChatRequest Req(params ChatMessage[] messages) => new("model-a", messages);

    private static List<JsonElement> Input(JsonElement body) => body.GetProperty("input").EnumerateArray().ToList();

    private static string TypeOf(JsonElement e) => e.GetProperty("type").GetString()!;

    private static readonly ToolCall C1 = new("c1", "read_file", "{\"path\": \"a.txt\"}");
    private static readonly ToolCall C2 = new("c2", "read_file", "{\"path\": \"b.txt\"}");

    [Fact]
    public void System_record_becomes_instructions()
    {
        var body = Body(Req(new ChatMessage("system", "be brief"), new ChatMessage("user", "hi")));
        Assert.Equal("be brief", body.GetProperty("instructions").GetString());
        Assert.Single(Input(body));
    }

    [Fact]
    public void Empty_system_record_sends_no_instructions() =>
        Assert.False(Body(Req(new ChatMessage("system", ""), new ChatMessage("user", "hi"))).TryGetProperty("instructions", out _));

    [Fact]
    public void Later_system_record_becomes_developer_message()
    {
        var input = Input(Body(Req(new ChatMessage("system", "s"), new ChatMessage("user", "hi"), new ChatMessage("system", "now french"))));
        Assert.Equal("developer", input[1].GetProperty("role").GetString());
        Assert.Equal("now french", input[1].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void User_images_carry_labels_and_pictures()
    {
        var m = new ChatMessage("user", "compare", Images: new[] { ImageRef.FromFile(WriteFile("a.png", Png(1))), ImageRef.FromFile(WriteFile("b.png", Png(2))) });
        var parts = Input(Body(Req(m)))[0].GetProperty("content").EnumerateArray().ToList();

        Assert.Equal(new[] { "input_text", "input_text", "input_image", "input_text", "input_image" }, parts.Select(TypeOf));
        Assert.Equal("compare", parts[0].GetProperty("text").GetString());
        Assert.Equal("image 1 of 2: a.png", parts[1].GetProperty("text").GetString());
        Assert.StartsWith("data:image/png;base64,", parts[2].GetProperty("image_url").GetString());
        Assert.Equal("image 2 of 2: b.png", parts[3].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("read_file")]
    public void Missing_image_becomes_the_stub_in_its_slot(string? by)
    {
        var gone = WriteFile("gone.png", Png(3));
        var m = new ChatMessage("user", "look", Images: new[] { ImageRef.FromFile(gone) }, By: by);
        File.Delete(gone);

        var parts = Input(Body(Req(m)))[0].GetProperty("content").EnumerateArray().ToList();
        using var chat = JsonDocument.Parse(RequestJson.SerialiseMessage(m, new ImageCache()));
        var chatStub = chat.RootElement.GetProperty("content")[1].GetProperty("text").GetString();

        Assert.Equal(2, parts.Count);
        Assert.Equal("input_text", TypeOf(parts[1]));
        Assert.Equal(chatStub, parts[1].GetProperty("text").GetString());
    }

    [Fact]
    public void Assistant_items_rebuild_in_stored_order()
    {
        const string reasoning = "{\"type\":\"reasoning\",\"id\":\"r1\",\"summary\":[],\"content\":[],\"encrypted_content\":\"zz\"}";
        var a = new ChatMessage("assistant", "looking", new[] { C1 },
            OutputItems: "[" + reasoning + ",{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]");
        var raw = Raw(Req(new ChatMessage("user", "go"), a));
        var input = Input(JsonDocument.Parse(raw).RootElement);

        Assert.Equal(new[] { "message", "reasoning", "message", "function_call" }, input.Select(TypeOf));
        Assert.Contains(reasoning, raw);
        Assert.Equal("assistant", input[2].GetProperty("role").GetString());
        Assert.Equal("looking", input[2].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("output_text", TypeOf(input[2].GetProperty("content")[0]));
        Assert.Equal("commentary", input[2].GetProperty("phase").GetString());
        Assert.Equal("c1", input[3].GetProperty("call_id").GetString());
        Assert.Equal("read_file", input[3].GetProperty("name").GetString());
    }

    [Fact]
    public void Stub_without_call_is_not_sent()
    {
        var a = new ChatMessage("assistant", "x", OutputItems: "[{\"type\":\"message\",\"phase\":\"final_answer\"},{\"type\":\"function_call\",\"call_id\":\"zz\"}]");
        Assert.DoesNotContain(Input(Body(Req(a))), e => TypeOf(e) == "function_call");
    }

    [Fact]
    public void Call_without_stub_follows_the_items()
    {
        var a = new ChatMessage("assistant", null, new[] { C1, C2 }, OutputItems: "[{\"type\":\"function_call\",\"call_id\":\"c1\"}]");
        var input = Input(Body(Req(a)));
        Assert.Equal(new[] { "c1", "c2" }, input.Select(e => e.GetProperty("call_id").GetString()));
    }

    [Fact]
    public void Second_message_stub_is_not_sent()
    {
        var a = new ChatMessage("assistant", "one\n\ntwo", OutputItems: "[{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"message\",\"phase\":\"final_answer\"}]");
        var input = Input(Body(Req(a)));
        Assert.Single(input);
        Assert.Equal("one\n\ntwo", input[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Message_stub_with_empty_content_is_not_sent()
    {
        var a = new ChatMessage("assistant", "", new[] { C1 }, OutputItems: "[{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]");
        Assert.Equal(new[] { "function_call" }, Input(Body(Req(a))).Select(TypeOf));
    }

    [Fact]
    public void Text_without_message_stub_goes_before_the_first_call()
    {
        var a = new ChatMessage("assistant", "first", new[] { C1 }, OutputItems: "[{\"type\":\"reasoning\",\"id\":\"r\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]");
        var input = Input(Body(Req(a)));
        Assert.Equal(new[] { "reasoning", "message", "function_call" }, input.Select(TypeOf));
        Assert.False(input[1].TryGetProperty("phase", out _));
    }

    [Fact]
    public void Assistant_without_items_sends_message_then_calls()
    {
        var input = Input(Body(Req(new ChatMessage("assistant", "reading", new[] { C1 }))));
        Assert.Equal(new[] { "message", "function_call" }, input.Select(TypeOf));
    }

    [Fact]
    public void A_rounds_outputs_follow_all_its_calls()
    {
        foreach (var items in new[] { null, "[{\"type\":\"function_call\",\"call_id\":\"c1\"},{\"type\":\"function_call\",\"call_id\":\"c2\"}]" })
        {
            var input = Input(Body(Req(
                new ChatMessage("user", "go"),
                new ChatMessage("assistant", null, new[] { C1, C2 }, OutputItems: items),
                new ChatMessage("tool", "A", ToolCallId: "c1"),
                new ChatMessage("tool", "B", ToolCallId: "c2"))));
            Assert.Equal(new[] { "message", "function_call", "function_call", "function_call_output", "function_call_output" }, input.Select(TypeOf));
            Assert.Equal(new[] { "c1", "c2", "c1", "c2" }, input.Skip(1).Select(e => e.GetProperty("call_id").GetString()));
            Assert.Equal("B", input[4].GetProperty("output").GetString());
        }
    }

    [Fact]
    public void A_reused_call_id_takes_its_own_rounds_output()
    {
        var input = Input(Body(Req(
            new ChatMessage("user", "go"),
            new ChatMessage("assistant", null, new[] { C1 }),
            new ChatMessage("tool", "r1", ToolCallId: "c1"),
            new ChatMessage("assistant", null, new[] { C1, C2 }),
            new ChatMessage("tool", "r2a", ToolCallId: "c1"),
            new ChatMessage("tool", "r2b", ToolCallId: "c2"))));
        Assert.Equal(new[] { "message", "function_call", "function_call_output", "function_call", "function_call", "function_call_output", "function_call_output" },
            input.Select(TypeOf));
        Assert.Equal(new[] { "r1", "r2a", "r2b" }, input.Where(e => TypeOf(e) == "function_call_output").Select(e => e.GetProperty("output").GetString()));
    }

    [Fact]
    public void An_unanswered_call_never_takes_a_later_rounds_output()
    {
        var input = Input(Body(Req(
            new ChatMessage("user", "go"),
            new ChatMessage("assistant", null, new[] { C1 }),
            new ChatMessage("user", "again"),
            new ChatMessage("assistant", null, new[] { C1 }),
            new ChatMessage("tool", "late", ToolCallId: "c1"))));
        Assert.Equal(new[] { "message", "function_call", "message", "function_call", "function_call_output" }, input.Select(TypeOf));
    }

    [Fact]
    public void Call_without_tool_record_has_no_output()
    {
        var input = Input(Body(Req(new ChatMessage("assistant", null, new[] { C1 }))));
        Assert.Equal(new[] { "function_call" }, input.Select(TypeOf));
    }

    [Fact]
    public void Tool_record_becomes_function_call_output()
    {
        var output = Input(Body(Req(new ChatMessage("tool", "result text", ToolCallId: "c9"))))[0];
        Assert.Equal("function_call_output", TypeOf(output));
        Assert.Equal("c9", output.GetProperty("call_id").GetString());
        Assert.Equal("result text", output.GetProperty("output").GetString());
    }

    [Fact]
    public void Elided_tool_result_keeps_its_call_id()
    {
        var input = Input(Body(Req(
            new ChatMessage("assistant", null, new[] { C1 }),
            new ChatMessage("tool", "[elided: 4,000 tokens]", ToolCallId: "c1"))));
        Assert.Equal("c1", input[1].GetProperty("call_id").GetString());
        Assert.Equal("[elided: 4,000 tokens]", input[1].GetProperty("output").GetString());
    }

    [Fact]
    public void Arguments_are_the_raw_text()
    {
        var call = Input(Body(Req(new ChatMessage("assistant", null, new[] { C1 }))))[0];
        Assert.Equal("{\"path\": \"a.txt\"}", call.GetProperty("arguments").GetString());
    }

    [Fact]
    public void Reasoning_content_is_never_sent() =>
        Assert.DoesNotContain("secret thinking", Raw(Req(new ChatMessage("assistant", "ok", ReasoningContent: "secret thinking"))));

    [Fact]
    public void Reserved_keys_refuse_overrides()
    {
        var overrides = JsonDocument.Parse("{\"stream\":false,\"store\":true,\"input\":[],\"reasoning\":{\"effort\":\"high\"}}").RootElement;
        var body = Body(new ChatRequest("model-a", new[] { new ChatMessage("user", "hi") }, BodyOverrides: overrides));
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.Single(Input(body));
        Assert.Equal("high", body.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public void Fixed_keys_are_present()
    {
        var body = Body(Req(new ChatMessage("user", "hi")), cacheKey: "k1");
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.Equal(new[] { "reasoning.encrypted_content" }, body.GetProperty("include").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("k1", body.GetProperty("prompt_cache_key").GetString());
        Assert.False(Body(Req(new ChatMessage("user", "hi"))).TryGetProperty("prompt_cache_key", out _));
    }

    private static ToolSpec Tool => new("read_file", "reads a file", JsonDocument.Parse("{\"type\":\"object\"}").RootElement);

    [Fact]
    public void Tools_are_strict_false()
    {
        var tool = Body(new ChatRequest("model-a", new[] { new ChatMessage("user", "hi") }, new[] { Tool })).GetProperty("tools")[0];
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("read_file", tool.GetProperty("name").GetString());
        Assert.False(tool.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public void Tool_choice_none_with_tools_is_sent()
    {
        var body = Body(new ChatRequest("model-a", new[] { new ChatMessage("user", "hi") }, new[] { Tool }, ToolChoice: "none"));
        Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal("none", body.GetProperty("tool_choice").GetString());
    }

    [Fact]
    public void Control_tokens_in_items_are_sent_byte_for_byte()
    {
        const string reasoning = "{\"type\":\"reasoning\",\"encrypted_content\":\"a<|im_end|>b\"}";
        Assert.Contains(reasoning, Raw(Req(new ChatMessage("assistant", "ok", OutputItems: "[" + reasoning + "]"))));
    }

    //a writer's default encoder re-escapes an apostrophe and every non-ascii character, so the stored text goes out as raw json
    [Fact]
    public void Reasoning_item_bytes_are_stored_bytes()
    {
        const string reasoning = "{\"type\":\"reasoning\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"don't é\"}],\"encrypted_content\":\"zz\"}";
        Assert.Contains(reasoning, Raw(Req(new ChatMessage("assistant", "ok", OutputItems: "[" + reasoning + "]"))));
    }

    //records built by hand to hold every shape the loop writes: items with and without summaries, and none at all
    private static List<ChatMessage> Rounds(int count)
    {
        var convo = new List<ChatMessage> { new("system", "s") };
        for (var r = 0; r < count; r++)
        {
            convo.Add(new ChatMessage("user", $"q{r}"));
            var call = new ToolCall($"c{r}", "read_file", "{\"path\":\"f" + r + "\"}");
            var items = (r % 3) switch
            {
                0 => "[{\"type\":\"reasoning\",\"id\":\"r" + r + "\",\"encrypted_content\":\"e\"},{\"type\":\"function_call\",\"call_id\":\"c" + r + "\"}]",
                1 => "[{\"type\":\"message\",\"phase\":\"commentary\"},{\"type\":\"function_call\",\"call_id\":\"c" + r + "\"}]",
                _ => null,
            };
            convo.Add(new ChatMessage("assistant", r % 3 == 1 ? "looking" : null, new[] { call },
                ReasoningContent: r % 3 == 0 && r % 2 == 0 ? "thought" : null, OutputItems: items));
            convo.Add(new ChatMessage("tool", $"out{r}", ToolCallId: $"c{r}"));
        }
        return convo;
    }

    private static string InputArray(IReadOnlyList<ChatMessage> messages)
    {
        var raw = Raw(new ChatRequest("model-a", messages));
        var start = raw.IndexOf("\"input\":", StringComparison.Ordinal) + "\"input\":".Length;
        var end = raw.IndexOf("],\"stream\"", StringComparison.Ordinal);
        return raw[start..end];
    }

    [Theory]
    [InlineData(ReasoningHistory.All)]
    [InlineData(ReasoningHistory.None)]
    public void Input_of_round_n_is_a_byte_prefix_of_round_n_plus_1(ReasoningHistory policy)
    {
        var all = Rounds(12);
        string? previous = null;
        for (var n = 2; n <= all.Count; n++)
        {
            var current = InputArray(ContextBudget.ShapeReasoning(all.Take(n).ToList(), policy));
            if (previous is not null) Assert.StartsWith(previous, current, StringComparison.Ordinal);
            previous = current;
        }
    }

    private static List<ChatMessage> Reload(IReadOnlyList<ChatMessage> messages) =>
        messages.Select(m =>
        {
            using var doc = JsonDocument.Parse(SessionStore.ChatJson(m));
            return SessionStore.ParseChatElement(doc.RootElement);
        }).ToList();

    [Fact]
    public void Restored_session_body_is_byte_equal()
    {
        var convo = Rounds(4);
        Assert.Equal(Raw(new ChatRequest("model-a", convo)), Raw(new ChatRequest("model-a", Reload(convo))));
    }

    [Fact]
    public void Resume_across_wires_round_trips()
    {
        var convo = Rounds(3);
        var before = Raw(new ChatRequest("model-a", convo));
        var loaded = Reload(convo);
        var chat = string.Concat(loaded.Select(m => RequestJson.SerialiseMessage(m)));
        Assert.DoesNotContain("encrypted_content", chat);
        Assert.Contains("\"reasoning_content\":\"thought\"", chat);
        Assert.Equal(before, Raw(new ChatRequest("model-a", Reload(loaded))));
    }
}
