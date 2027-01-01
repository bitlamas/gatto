using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;

namespace Gatto.Tests;

//the figures /context draws, from a counter that stands in for llama-server or from the characters
public class ContextCountTests
{
    //counts a request as its total and each text as one token per two characters, and can fail one text
    private sealed class FakeCounter(int total, string? failOn = null) : ITokenCounter
    {
        public ChatRequest? Counted;
        public Task<int?> CountInputTokensAsync(ChatRequest request, CancellationToken ct) { Counted = request; return Task.FromResult<int?>(total); }
        public Task<int?> TokenizeCountAsync(string text, CancellationToken ct) =>
            Task.FromResult<int?>(failOn is not null && text.Contains(failOn) ? null : text.Length / 2);
    }

    private static readonly ToolSpec Read = new("read_file", "reads", JsonDocument.Parse("{\"type\":\"object\"}").RootElement);
    private static readonly ToolSpec Ext = new("ask_user", "asks", JsonDocument.Parse("{\"type\":\"object\"}").RootElement);

    private static ContextInputs Inputs(IReadOnlyList<ChatMessage>? sent, int? lastPrompt = null, double ratio = 1.0, string? timings = null, Usage? usage = null) => new(
        "m", "sys text", [new ContextPartText("system prompt", ContextGroup.Prefix, new string('s', 400))],
        [Read], [("ask_user", Ext)],
        new RequestShape([Read, Ext], null, null, ReasoningHistory.All, sent),
        65_536, 0.8, ratio, lastPrompt, timings, usage);

    private static readonly ChatMessage[] Sent =
    [
        new("system", "sys text"),
        new("user", new string('u', 100)),
        new("assistant", new string('a', 60), [new ToolCall("c1", "read_file", "{}")], ReasoningContent: new string('r', 200)),
        new("tool", new string('t', 1000), ToolCallId: "c1"),
        new("tool", new string('t', 600), ToolCallId: "c2"),
    ];

    private static BaselineSources Held(IReadOnlyList<PolicyMark> policy, IReadOnlyList<ContextBlockMark> blocks) => new(null, null, [], policy, "", "", Blocks: blocks);

    //the note a resume puts ahead of a typed message is gatto's, so the user row holds the typed words alone
    [Fact]
    public async Task WHAT_A_RESUME_TOLD_THE_MODEL_IS_ITS_OWN_ROW_AND_NOT_THE_USERS_WORDS()
    {
        var told = new SessionUpdate(new string('n', 600), Held([], []), 1);
        var sent = ContextBudget.ShapeUpdates([new("system", "sys text"), new("user", new string('u', 100)), new("user", new string('v', 60), Update: told)]);
        var f = await ContextCount.BuildAsync(Inputs(sent), new FakeCounter(2_000), CancellationToken.None);

        Assert.InRange(Assert.Single(f.Parts, p => p.Label == "user").Tokens, 80, 82);
        var notes = Assert.Single(f.Parts, p => p.Label == "resume notes");
        Assert.Equal((ContextGroup.Messages, "1", 300), (notes.Group, notes.Detail, notes.Tokens));
        Assert.DoesNotContain((await ContextCount.BuildAsync(Inputs(Sent), new FakeCounter(2_000), CancellationToken.None)).Parts, p => p.Label == "resume notes");
    }

    //the note is written by the resume itself here, so its wording and the split cannot part, and what it did not carry is not counted from it
    [Fact]
    public void WHAT_AN_EXTENSION_ADDED_IN_A_RESUME_NOTE_IS_ITS_OWN_AND_THE_REST_STAYS_IN_THE_NOTE()
    {
        var sources = Held([new("ruled", "a new rule"), new("same", "an old rule")], [new("grown", new string('g', 900)), new("same", new string('s', 900))]);
        var delta = new Gatto.Core.Session.ResumeDelta("2027-01-02", [], [], [], [], [], [sources.Policy[0]], [], false, false) { BlocksSet = [sources.Blocks![0]] };
        var told = new SessionUpdate(Gatto.Core.Session.ResumeUpdate.Text(delta, null, null)!, sources, 1);
        var sent = ContextBudget.ShapeUpdates([new("system", "sys text"), new("user", "go", Update: told)]);

        var parts = ContextCount.Parts(Inputs(sent) with { Sources = Held([], [new("same", new string('s', 900))]), ExtensionTools = [] });
        var ruled = parts.Single(p => p.Label == "ruled.csx");

        var (grown, same, notes) = (parts.Single(p => p.Label == "grown.csx"), parts.Single(p => p.Label == "same.csx"), parts.Single(p => p.Label == "resume notes"));
        Assert.EndsWith(new string('g', 900), grown.Text, StringComparison.Ordinal);
        Assert.Equal(900, same.Text.Length);
        Assert.DoesNotContain("ggg", notes.Text, StringComparison.Ordinal);
        Assert.Contains("Today's date is now 2027-01-02.", notes.Text, StringComparison.Ordinal);
        Assert.Contains("a new rule", ruled.Text, StringComparison.Ordinal);
        Assert.Equal(told.Text.Length, grown.Text.Length + ruled.Text.Length + notes.Text.Length);
    }

    //an extension's policy line, its text and its tools are one row, or the one that takes too much is spread over three totals
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALL_THAT_AN_EXTENSION_ADDS_IS_ONE_ROW_AND_THE_LARGEST_COMES_FIRST(bool exact)
    {
        ToolSpec Tool(string name, int size) => new(name, new string('d', size), Read.ParametersSchema);
        var inputs = Inputs(Sent) with
        {
            SystemParts =
            [
                new ContextPartText("system prompt", ContextGroup.Prefix, new string('s', 400)),
                new ContextPartText("session", ContextGroup.Prefix, "This is session s-1."),
            ],
            Sources = Held([new("small", new string('p', 40))], [new("greedy", new string('n', 800))]),
            ExtensionTools = [("small", Tool("one", 10)), ("greedy", Tool("two", 2_000)), ("greedy", Tool("three", 1_000)), ("no_text", Tool("four", 500))],
        };
        var f = await ContextCount.BuildAsync(inputs, exact ? new FakeCounter(9_000) : null, CancellationToken.None);

        var rows = f.Parts.Where(p => p.Group == ContextGroup.Extensions).ToList();
        Assert.Equal(["greedy.csx", "no_text.csx", "small.csx"], rows.Select(p => p.Label));
        Assert.True(rows[0].Tokens >= 3_800 / (exact ? 2 : 4), $"{rows[0].Tokens} tokens leave a tool or the text out");
        //the prefix's own rows come first, the template's among them, and the extensions close the prefix
        Assert.Equal(exact ? ["system prompt", "session", "tools", ContextCount.TemplateMarkup] : ["system prompt", "session", "tools"],
            f.Parts.TakeWhile(p => p.Group == ContextGroup.Prefix).Select(p => p.Label));
        Assert.Equal("user", f.Parts.SkipWhile(p => p != rows[^1]).ElementAt(1).Label);
    }

    //a background end is gatto's record and not the user's words, so the user group holds the typed message alone
    [Fact]
    public async Task A_BACKGROUND_END_COUNTS_ON_ITS_OWN_LINE_AND_NOT_AS_THE_USERS_WORDS()
    {
        ChatMessage[] sent =
        [
            new("system", "sys text"),
            new("user", new string('u', 100)),
            new("assistant", new string('a', 60)),
            new("user", "background task 1 ended · exit 0 · 3s\n" + new string('o', 400), Gloss: "exit 0", Background: 1),
        ];
        var f = await ContextCount.BuildAsync(Inputs(sent), new FakeCounter(2_000), CancellationToken.None);

        Assert.Equal(50, Assert.Single(f.Parts, p => p.Label == "user").Tokens);
        var end = Assert.Single(f.Parts, p => p.Label == "background");
        Assert.Equal((ContextGroup.Messages, "1"), (end.Group, end.Detail));
        Assert.True(end.Tokens > 200);
    }

    [Fact]
    public async Task WITH_NO_BACKGROUND_END_THERE_IS_NO_BACKGROUND_LINE()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent), new FakeCounter(2_000), CancellationToken.None);
        Assert.DoesNotContain(f.Parts, p => p.Label == "background");
    }

    [Fact]
    public async Task On_the_exact_path_each_part_is_the_servers_count_and_the_template_takes_the_rest()
    {
        var counter = new FakeCounter(2_000);
        var f = await ContextCount.BuildAsync(Inputs(Sent), counter, CancellationToken.None);

        Assert.True(f.Exact);
        Assert.False(f.FellBack);
        Assert.Equal(2_000, f.Total);
        Assert.Equal(2_000, f.Parts.Sum(p => p.Tokens));
        var markup = Assert.Single(f.Parts, p => p.Label == ContextCount.TemplateMarkup);
        Assert.Equal(ContextGroup.Prefix, markup.Group);
        Assert.Equal(200, Assert.Single(f.Parts, p => p.Label == "system prompt").Tokens);
        Assert.Equal(800, Assert.Single(f.Parts, p => p.Label == "tool results" && p.Detail == "2").Tokens);
        Assert.Equal(100, Assert.Single(f.Parts, p => p.Label == "reasoning").Tokens);
        Assert.Contains(f.Parts, p => p.Label == "tools" && p.Detail == "1 built-in");
        Assert.Equal(ContextGroup.Extensions, Assert.Single(f.Parts, p => p.Label == "ask_user.csx").Group);
        Assert.Equal(ContextGroup.User, Assert.Single(f.Parts, p => p.Label == "user").Group);
        //the count describes the request as sent, so the counter is handed the last-sent messages and the tools
        Assert.Same(Sent, counter.Counted!.Messages);
        Assert.Equal(2, counter.Counted.Tools!.Count);
    }

    [Fact]
    public async Task On_the_estimate_path_parts_are_characters_over_four_scaled_by_the_ratio_and_the_total_is_the_servers()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent, lastPrompt: 5_000, ratio: 2.0), null, CancellationToken.None);

        Assert.False(f.Exact);
        Assert.False(f.FellBack);
        Assert.Equal(5_000, f.Total);
        Assert.Equal(200, Assert.Single(f.Parts, p => p.Label == "system prompt").Tokens);
        Assert.DoesNotContain(f.Parts, p => p.Label == ContextCount.TemplateMarkup);
    }

    //one failed call drops the whole report to the estimate, never a mix of exact and estimated rows
    [Fact]
    public async Task A_failed_count_falls_back_to_the_estimate_and_says_so()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent, lastPrompt: 900), new FakeCounter(2_000, failOn: "ttt"), CancellationToken.None);

        Assert.False(f.Exact);
        Assert.True(f.FellBack);
        Assert.Equal(900, f.Total);
    }

    //a template can refuse a request with no user turn, so the count carries an empty one, the wrapper the first message will have
    [Fact]
    public async Task Before_the_first_request_the_report_is_the_system_and_the_tools_only()
    {
        var counter = new FakeCounter(700);
        var f = await ContextCount.BuildAsync(Inputs(null), counter, CancellationToken.None);

        Assert.True(f.BeforeFirstRequest);
        Assert.True(f.Exact);
        Assert.DoesNotContain(f.Parts, p => p.Group is not (ContextGroup.Prefix or ContextGroup.Extensions));
        Assert.Collection(counter.Counted!.Messages,
            m => { Assert.Equal("system", m.Role); Assert.Equal("sys text", m.Content); },
            m => { Assert.Equal("user", m.Role); Assert.Equal("", m.Content); });
    }

    //a cloud server reports the cached part of the prompt in its usage, and llama-server's timings win where both are present
    [Fact]
    public async Task The_cache_line_reads_a_cloud_servers_cached_tokens()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent, usage: new Usage(1_000, 5, 800)), null, CancellationToken.None);
        Assert.Equal(new ContextCache(800, 200), f.Cache);

        var both = await ContextCount.BuildAsync(Inputs(Sent, timings: "{\"cache_n\":40,\"prompt_n\":2}", usage: new Usage(1_000, 5, 800)), null, CancellationToken.None);
        Assert.Equal(new ContextCache(40, 2), both.Cache);

        var silent = await ContextCount.BuildAsync(Inputs(Sent, usage: new Usage(1_000, 5)), null, CancellationToken.None);
        Assert.Null(silent.Cache);
    }

    [Fact]
    public async Task The_cache_line_reads_the_last_timings()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent, timings: "{\"cache_n\":40880,\"prompt_n\":222}"), null, CancellationToken.None);
        Assert.Equal(new ContextCache(40_880, 222), f.Cache);

        var none = await ContextCount.BuildAsync(Inputs(Sent, timings: "{\"predicted_n\":5}"), null, CancellationToken.None);
        Assert.Null(none.Cache);
    }

    [Fact]
    public void The_registry_tells_an_extension_tool_from_a_built_in_one()
    {
        var tools = new ToolRegistry();
        tools.Register(new ReadFileTool());
        tools.Register(new SpyExtension(), extension: true);

        Assert.False(tools.IsExtension("read_file"));
        Assert.True(tools.IsExtension("spy_ext"));
    }

    private sealed class SpyExtension : ITool
    {
        public string Name => "spy_ext";
        public string Description => "spy";
        public JsonElement ParametersSchema => JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct) => Task.FromResult(new ToolResult("ok"));
    }

    private static readonly string Compacted = "sys text\n\n" + Compactor.SessionLine("5e55") + "\n\n" + Compactor.BuildContext(new string('c', 800), "old.jsonl", null);

    //the summary sits in the system message and is what the conversation became, so it leads the conversation's rows and the estimate counts it
    [Fact]
    public async Task The_compact_summary_has_its_row_before_and_after_the_first_request()
    {
        var before = await ContextCount.BuildAsync(Inputs(null) with { SystemText = Compacted }, null, default);
        var after = await ContextCount.BuildAsync(Inputs([new("system", Compacted), .. Sent.Skip(1)]) with { SystemText = Compacted }, null, default);

        foreach (var f in new[] { before, after })
        {
            var row = Assert.Single(f.Parts, p => p.Label == ContextCount.CompactSummary);
            Assert.Equal(ContextGroup.Messages, row.Group);
            Assert.InRange(row.Tokens, 200, 225);
            Assert.Same(row, f.Parts.First(p => p.Group is not (ContextGroup.Prefix or ContextGroup.Extensions)));
        }
        Assert.Equal(before.Parts.Sum(p => p.Tokens), before.Total);
    }

    //the figures are of the request last sent, so a prompt composed since then adds no row to them
    [Fact]
    public async Task A_summary_the_last_request_did_not_carry_has_no_row()
    {
        var f = await ContextCount.BuildAsync(Inputs(Sent) with { SystemText = Compacted }, null, default);

        Assert.DoesNotContain(f.Parts, p => p.Label == ContextCount.CompactSummary);
    }

    //the composition names each block by its source, the parts /context counts
    [Fact]
    public void The_composition_splits_its_system_text_by_source()
    {
        var role = new Gatto.Roles.RoleFile("coder", null, null, Array.Empty<string>(), false, "role words", Gatto.Roles.Models.ThinkingLevel.Medium, null, null, 10, true, null, null, null, null);
        var c = Gatto.Roles.RoleComposition.Compose(role, null, [("a.md", "alpha"), ("b.md", "beta")], null, modelName: "test-model", os: "Windows", sessionId: null, guideLine: null, cwd: null,
            memoryIndex: "- a fact");

        var labels = c.SystemParts!.Select(p => (p.Label, p.Detail)).ToList();
        Assert.Equal([("system prompt", null), ("role", "coder"), ("context files", "2"), ("memory index", null)], labels);
        Assert.All(c.SystemParts!, p => Assert.Contains(p.Text.Split("\n\n")[0], c.SystemText));
        Assert.Equal(c.SystemText.Length, c.SystemParts!.Sum(p => p.Text.Length) + 2 * (c.SystemParts!.Count - 1) + 0);
    }

    private static readonly SystemPartMark[] Marks = [new("system prompt", null, 4), new("system prompt", null, 3), new(null, null, 5), new("context files", "2", 1), new("session", null, 2)];

    //an extension's block has its own row from the sources, so its text is stepped over and is on no row here
    [Theory]
    [InlineData("")]
    [InlineData("\n\nwhat a compaction added")]
    public void THE_MARKS_SPLIT_A_TEXT_INTO_THE_PARTS_IT_WAS_COMPOSED_FROM(string behind)
    {
        var parts = ContextCount.SystemParts("head\n\nenv\n\nzzzzz\n\nf\n\nid" + behind, Marks)!;

        Assert.Equal([("system prompt", null, "head\n\nenv"), ("context files", "2", "f"), ("session", null, "id")], parts.Select(p => (p.Label, p.Detail, p.Text)));
        Assert.All(parts, p => Assert.Equal(ContextGroup.Prefix, p.Group));
    }

    //a text the marks do not describe is split by none of them, and the screen keeps the parts it was handed
    [Fact]
    public void MARKS_PAST_THE_END_OF_A_TEXT_SPLIT_NOTHING()
    {
        Assert.Null(ContextCount.SystemParts("head\n\nenv\n\nzzzzz\n\nf\n\ni", Marks));
        Assert.Null(ContextCount.SystemParts("head", Marks));
        Assert.Null(ContextCount.SystemParts("head", [new("system prompt", null, -1)]));
        Assert.Null(ContextCount.SystemParts("head", []));
        Assert.Null(ContextCount.SystemParts("head", null));
    }
}
