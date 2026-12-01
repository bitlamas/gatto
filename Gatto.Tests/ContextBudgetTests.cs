using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Tools;

namespace Gatto.Tests;

public class ContextBudgetTests
{
    private static ChatMessage User(string text) => new("user", text);
    private static ChatMessage Assistant(string? text, params ToolCall[] calls) =>
        new("assistant", text, calls.Length > 0 ? calls : null);
    private static ChatMessage Tool(string content, string id) => new("tool", content, ToolCallId: id);

    //one round is a call and its 1000-char result, about 250 tokens
    private static void AddRound(List<ChatMessage> list, int i)
    {
        list.Add(Assistant(null, new ToolCall($"c{i}", "shell", "{}")));
        list.Add(Tool(new string('x', 1000), $"c{i}"));
    }

    private static List<ChatMessage> Rounds(int n)
    {
        var list = new List<ChatMessage> { User("u") };
        for (var i = 0; i < n; i++) AddRound(list, i);
        return list;
    }

    private static ChatMessage End(int n, string head, int outputChars) =>
        new("user", head + "\n" + new string('y', outputChars), Gloss: "exit 0", Background: n);

    //a background end is a user-role record, and a 50,000-character one would otherwise ride every request
    [Theory]
    [InlineData("background task 2 ended · exit 0 · 3s", 600)]
    [InlineData("background task 2 ended · exit 0 · 3s", 6_000)]
    [InlineData("background task 2 killed by /tasks · 1m 04s", 6_000)]
    public void A_BACKGROUND_END_IS_CUT_TO_ITS_HEAD_LINE_WITH_NO_KEPT_HEAD(string head, int outputChars)
    {
        var msgs = Rounds(40);
        var end = End(2, head, outputChars);
        msgs.Insert(1, end);

        var (result, elided, _, through) = ContextBudget.Apply(msgs, 10_500, msgs.Count);

        Assert.Equal($"[elided: {head}, {end.Content!.Length} chars — output elided]", result[1].Content);
        Assert.Equal(2, result[1].Background);
        Assert.True(elided > 1);
        Assert.True(through > 1);
    }

    [Fact]
    public void A_TYPED_USER_RECORD_IS_NEVER_CUT_AND_A_CUT_END_IS_CUT_AGAIN_BELOW_THE_FRONTIER()
    {
        var msgs = Rounds(40);
        var typed = User(new string('t', 6_000));
        msgs.Insert(1, typed);
        msgs.Insert(2, End(1, "background task 1 ended · exit 0 · 3s", 6_000));

        var (first, _, _, through) = ContextBudget.Apply(msgs, 10_500, msgs.Count);
        var (again, elided, _, _) = ContextBudget.Apply(msgs, 10_500, msgs.Count, elidedThrough: through, extend: false);

        Assert.Same(typed, first[1]);
        Assert.StartsWith("[elided: background task 1 ended", first[2].Content, StringComparison.Ordinal);
        Assert.Equal(first[2].Content, again[2].Content);   //the prefix the server holds stays the same
        Assert.True(elided > 0);
    }

    //once the count crosses the elision line, the cut goes down to the lower line in the same request
    [Fact]
    public void Apply_cuts_down_to_the_lower_line_in_one_step()
    {
        var msgs = Rounds(40);   //about 10000 tokens against 10500, past the 90% line

        var (result, elided, _, _) = ContextBudget.Apply(msgs, 10_500, msgs.Count);

        Assert.True(elided > 0);
        Assert.True(ContextBudget.Estimate(result) < 0.60 * 10_500, $"{ContextBudget.Estimate(result)} tokens after the cut");
    }

    //cutting to just under 90% moved the frontier 26 times in these 30 rounds, each move a new prefix for the server to read again
    [Fact]
    public void The_frontier_moves_rarely_as_the_conversation_grows()
    {
        const int window = 17_000;
        var list = Rounds(57);   //about 84% of the window
        var through = 0;
        var moves = 0;
        for (var r = 0; r < 30; r++)   //30 rounds of about 250 tokens, about 44% of the window
        {
            AddRound(list, 57 + r);
            var (_, _, _, now) = ContextBudget.Apply(list, window, list.Count - 2, elidedThrough: through);
            if (now != through) moves++;
            through = now;
        }
        Assert.True(moves <= 2, $"the frontier moved {moves} times in 30 rounds");
    }

    //while auto-compaction is armed nothing new is cut, and what an earlier request cut stays cut so its prefix holds
    [Fact]
    public void Apply_in_frontier_only_mode_recuts_below_the_frontier_and_nothing_beyond()
    {
        var msgs = Rounds(40);   //over the 90% line of 10500, so the normal mode would cut further
        //index 0 is the user message, rounds are an assistant and a tool, so the tools sit at 2, 4, 6 and on
        var (result, elided, _, through) = ContextBudget.Apply(msgs, 10_500, msgs.Count, elidedThrough: 5, extend: false);

        Assert.Equal(2, elided);
        Assert.StartsWith("[elided:", result[2].Content);
        Assert.StartsWith("[elided:", result[4].Content);
        Assert.Equal(new string('x', 1000), result[6].Content);
        Assert.Equal(5, through);
    }

    [Fact]
    public void Estimate_SumsContentCharsDividedByFour()
    {
        Assert.Equal(2, ContextBudget.Estimate(new[] { User("12345678") }));
    }

    [Fact]
    public void Estimate_CountsToolCallArgumentJson()
    {
        //the expected value divides 4 content plus 7 argument chars by 4.
        var m = Assistant("abcd", new ToolCall("id", "name", "{\"k\":1}"));
        Assert.Equal(2, ContextBudget.Estimate(new[] { m }));
    }

    [Fact]
    public void Estimate_TreatsNullContentAsZero()
    {
        //null content adds nothing, and 2 argument chars round down to 0.
        var m = Assistant(null, new ToolCall("i", "n", "ab"));
        Assert.Equal(0, ContextBudget.Estimate(new[] { m }));
        //null content is zero for a tool message too.
        Assert.Equal(0, ContextBudget.Estimate(new[] { new ChatMessage("tool", null, ToolCallId: "x") }));
    }

    [Fact]
    public void Estimate_SumsAcrossMessages()
    {
        //the expected value divides the sum of every string, 19 chars, by 4.
        var msgs = new[]
        {
            User("12345678"),
            Assistant("abcd", new ToolCall("id", "name", "{\"k\":1}")),
            new ChatMessage("tool", null, ToolCallId: "id"),
        };
        Assert.Equal(4, ContextBudget.Estimate(msgs));
    }

    [Fact]
    public void Estimate_CountsReasoningContent()
    {
        //reasoning text enters every request, the estimate must count it. uncounted, the largest window consumer stays invisible to elision, warnings and compaction
        var withReasoning = new ChatMessage("assistant", "abcd", ReasoningContent: new string('r', 400));

        Assert.Equal((4 + 400) / 4, ContextBudget.Estimate(new[] { withReasoning }));
        Assert.Equal(1, ContextBudget.Estimate(new[] { Assistant("abcd") }));   //the same message without reasoning keeps its old estimate.
    }

    [Fact]
    public void Apply_NullBudget_IsPassthrough()
    {
        var msgs = new[] { User("hello"), Tool(new string('a', 100), "c1") };
        var (result, elided, over, _) = ContextBudget.Apply(msgs, null, msgs.Length);
        Assert.Same(msgs, result);
        Assert.Equal(0, elided);
        Assert.False(over);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void Apply_ZeroOrNegativeBudget_IsPassthrough(int budget)
    {
        var msgs = new[] { User("hello"), Tool(new string('a', 100), "c1") };
        var (result, elided, over, _) = ContextBudget.Apply(msgs, budget, msgs.Length);
        Assert.Same(msgs, result);
        Assert.Equal(0, elided);
        Assert.False(over);
    }

    [Fact]
    public void Apply_UnderNinetyPercent_IsPassthrough()
    {
        var msgs = new[] { User("hello"), Tool(new string('a', 100), "c1") };
        //the fixture estimates about 26 tokens, far under 90 percent of the budget.
        var (result, elided, over, _) = ContextBudget.Apply(msgs, 10000, msgs.Length);
        Assert.Same(msgs, result);
        Assert.Equal(0, elided);
        Assert.False(over);
    }

    [Fact]
    public void Apply_ElidesOldestFirst_WithExactStubText_AndReEstimatesToStop()
    {
        var msgs = new[]
        {
            User("u"),
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('a', 400), "c1"),
            Assistant(null, new ToolCall("c2", "read_file", "{}")),
            Tool(new string('b', 400), "c2"),
            User("u2"),
        };
        //estimate starts at 201 against a 198 limit. eliding the oldest tool drops below it, so exactly one elision happens.
        var (result, elided, over, _) = ContextBudget.Apply(msgs, 220, msgs.Length);

        Assert.Equal(1, elided);
        Assert.Equal("[elided: shell result, 400 chars — re-run if needed]", result[2].Content);
        Assert.Equal(new string('b', 400), result[4].Content); //the newer tool result must survive unelided.
        Assert.False(over);
        //elision must not change the caller's list or records.
        Assert.Equal(new string('a', 400), msgs[2].Content);
    }

    [Fact]
    public void Apply_FallsBackToLiteralTool_WhenIdUnresolvable()
    {
        var msgs = new[]
        {
            User("u"),
            Tool(new string('a', 400), "orphan"), //no earlier assistant maps this id, forcing the fallback stub.
            User("u2"),
        };
        //estimate of 100 against the 90 percent limit of budget 100, so elision triggers.
        var (result, elided, _, _) = ContextBudget.Apply(msgs, 100, msgs.Length);
        Assert.Equal(1, elided);
        Assert.Equal("[elided: tool result, 400 chars — re-run if needed]", result[1].Content);
    }

    //the server counts more than chars/4, so the measured ratio scales the estimate and elision fires at the real 90 percent
    [Fact]
    public void Apply_elides_on_the_measured_ratio_where_the_raw_estimate_stays_under()
    {
        var msgs = new[]
        {
            User("u"),
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('a', 400), "c1"),
            User("u2"),
        };
        //the estimate is 101 against a limit of 180, and twice that is over it
        var (raw, rawElided, _, rawThrough) = ContextBudget.Apply(msgs, 200, msgs.Length);
        Assert.Same(msgs, raw);
        Assert.Equal((0, 0), (rawElided, rawThrough));

        var (measured, elided, over, through) = ContextBudget.Apply(msgs, 200, msgs.Length, ratio: 2.0);
        Assert.Equal(1, elided);
        Assert.StartsWith("[elided: shell result", measured[2].Content);
        Assert.Equal(3, through);
        Assert.False(over);
    }

    //a large result keeps its first lines and says how much is cut, so the first line of a file survives elision
    [Fact]
    public void A_large_result_keeps_its_head_and_names_the_cut()
    {
        var body = "ALPHA\r\n" + string.Join("\r\n", Enumerable.Range(0, 200).Select(i => $"line {i} of filler text"));
        var msgs = new[]
        {
            User("u"),
            Assistant(null, new ToolCall("c1", "read_file", "{}")),
            Tool(body, "c1"),
            User("u2"),
        };
        var (result, elided, _, _) = ContextBudget.Apply(msgs, 100, msgs.Length);

        Assert.Equal(1, elided);
        var trimmed = result[2].Content!;
        Assert.StartsWith("ALPHA\r\nline 0 of filler text\r\n", trimmed);
        Assert.Contains($"[elided: read_file result, {body.Length} chars, the first ", trimmed);
        Assert.EndsWith(" shown above — re-run if needed]", trimmed);
        Assert.True(trimmed.Length < 450, $"the trimmed result is {trimmed.Length} chars");
        Assert.DoesNotContain("line 199", trimmed);
    }

    //the tool definitions ride every request, so the estimate of a request must count them or the measured ratio absorbs them
    [Fact]
    public void EstimateTools_counts_names_descriptions_and_schemas()
    {
        var schema = System.Text.Json.JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        var specs = new[] { new ToolSpec("abcd", new string('d', 396), schema) };

        Assert.Equal((4 + 396 + schema.GetRawText().Length + ContextBudget.ToolEnvelopeChars) / 4, ContextBudget.EstimateTools(specs));
        Assert.Equal(0, ContextBudget.EstimateTools([]));
    }

    //a ratio that falls must not bring a trimmed result back, that would change the prefix the server holds
    [Fact]
    public void Apply_keeps_what_it_trimmed_before_when_the_ratio_falls()
    {
        var msgs = new[]
        {
            User("u"),
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('a', 400), "c1"),
            Assistant(null, new ToolCall("c2", "read_file", "{}")),
            Tool(new string('b', 400), "c2"),
            User("u2"),
        };
        var (result, elided, _, through) = ContextBudget.Apply(msgs, 10_000, msgs.Length, ratio: 1.0, elidedThrough: 3);

        Assert.Equal(1, elided);
        Assert.StartsWith("[elided: shell result", result[2].Content);
        Assert.Equal(new string('b', 400), result[4].Content);
        Assert.Equal(3, through);
    }

    private static ChatMessage Thought(string text, string reasoning) =>
        new("assistant", text, ReasoningContent: reasoning);

    private static IReadOnlyList<ChatMessage> ThoughtChain(int n) =>
        Enumerable.Range(0, n).Select(i => Thought($"answer {i}", $"thinking {i}")).ToList();

    [Fact]
    public void ShapeReasoning_leaves_content_and_message_count_alone()
    {
        var input = ThoughtChain(6);
        var shaped = ContextBudget.ShapeReasoning(input, ReasoningHistory.None);

        Assert.Equal(input.Count, shaped.Count);
        Assert.Equal(input.Select(m => m.Content), shaped.Select(m => m.Content));
        //shaping must not mutate the caller's list, so the session file keeps every reasoning block.
        Assert.All(input, m => Assert.NotNull(m.ReasoningContent));
    }

    [Fact]
    public void ShapeReasoning_all_is_the_identity_and_none_strips_everything()
    {
        var input = ThoughtChain(5);

        Assert.Same(input, ContextBudget.ShapeReasoning(input, ReasoningHistory.All));
        Assert.All(ContextBudget.ShapeReasoning(input, ReasoningHistory.None), m => Assert.Null(m.ReasoningContent));
    }

    [Fact]
    public void ShapeReasoning_returns_the_input_when_there_is_nothing_to_strip()
    {
        //when no message has reasoning, the call returns the input itself, with no allocation
        var input = new[] { User("hi"), Assistant("there") };
        Assert.Same(input, ContextBudget.ShapeReasoning(input, ReasoningHistory.None));
    }

    [Theory]
    [InlineData(ReasoningHistory.All)]
    [InlineData(ReasoningHistory.None)]
    public void ShapeReasoning_is_prefix_stable_as_the_conversation_grows(ReasoningHistory policy)
    {
        //each round's request must repeat the previous bytes, one differing token re-prefills all after it. a longer request alone is not enough, the boundary moves
        var convo = new List<ChatMessage>();
        IReadOnlyList<ChatMessage>? prev = null;
        for (var round = 0; round < 12; round++)
        {
            var thought = Thought($"answer {round}", $"thinking {round}");
            //every third record carries output items, one of them with no reasoning text, as the responses wire records them
            if (round % 3 == 0) thought = thought with { OutputItems = $"[{{\"type\":\"reasoning\",\"n\":{round}}},{{\"type\":\"message\",\"phase\":\"final_answer\"}}]" };
            if (round == 6) thought = thought with { ReasoningContent = null };
            convo.Add(thought);
            var shaped = ContextBudget.ShapeReasoning(convo, policy);

            if (prev is not null)
                for (var i = 0; i < prev.Count; i++)
                {
                    Assert.Equal(prev[i].Content, shaped[i].Content);
                    Assert.True(prev[i].ReasoningContent == shaped[i].ReasoningContent,
                        $"round {round}: message {i} changed mid-history ('{prev[i].ReasoningContent}' → '{shaped[i].ReasoningContent}') — prefix cache invalidated");
                    Assert.Equal(prev[i].OutputItems, shaped[i].OutputItems);
                }
            prev = shaped;
        }
    }

    [Fact]
    public void ShapeReasoning_none_filters_items_without_reasoning_content()
    {
        var input = new[] { Assistant("there") with { OutputItems = "[{\"type\":\"reasoning\"},{\"type\":\"function_call\",\"call_id\":\"c1\"}]" } };
        var shaped = ContextBudget.ShapeReasoning(input, ReasoningHistory.None);
        Assert.Equal("[{\"type\":\"function_call\",\"call_id\":\"c1\"}]", shaped[0].OutputItems);
    }

    [Fact]
    public void ShapeReasoning_all_keeps_items()
    {
        var input = new[] { Assistant("there") with { OutputItems = "[{\"type\":\"reasoning\"}]" } };
        Assert.Same(input, ContextBudget.ShapeReasoning(input, ReasoningHistory.All));
    }

    [Fact]
    public void ElideBefore_protects_the_whole_turn_until_the_window_fills()
    {
        const int turnUser = 7;
        for (var rounds = 1; rounds <= ContextBudget.RecentRounds; rounds++)
        {
            var starts = Enumerable.Range(0, rounds).Select(i => turnUser + 1 + i * 2).ToList();
            Assert.Equal(turnUser, ContextBudget.ElideBefore(starts, turnUser));
        }
    }

    [Fact]
    public void ElideBefore_advances_one_round_at_a_time_once_older_rounds_exist()
    {
        //protecting the last three rounds makes the boundary the start of round two, index 4.
        const int turnUser = 0;
        var starts = new List<int> { 1, 4, 9, 16 };
        Assert.Equal(4, ContextBudget.ElideBefore(starts, turnUser));

        starts.Add(25);                                                  //adding round 5 shifts the protected window to rounds 3 through 5.
        Assert.Equal(9, ContextBudget.ElideBefore(starts, turnUser));
    }

    [Fact]
    public void ElideBefore_never_moves_backwards_across_a_turn()
    {
        //the boundary may only advance, so each round's stub set is a superset of the last. a retreat would un-elide a result and re-prefill the whole conversation
        const int turnUser = 3;
        var starts = new List<int>();
        var previous = 0;
        for (var round = 1; round <= 40; round++)
        {
            starts.Add(turnUser + 1 + round * 3);
            var boundary = ContextBudget.ElideBefore(starts, turnUser);
            Assert.True(boundary >= previous, $"round {round}: boundary went backwards {previous} → {boundary}");
            previous = boundary;
        }
        Assert.True(previous > turnUser, "after 40 rounds the boundary must have advanced past the turn start");
    }

    [Fact]
    public void Apply_skips_results_too_small_to_be_worth_a_prefix_invalidation()
    {
        //each elision invalidates the cached prefix from that index onward. stubbing a small result buys nothing for that cost.
        var msgs = new[]
        {
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('s', 150), "c1"),
            Assistant(null, new ToolCall("c2", "read_file", "{}")),
            Tool(new string('a', 4000), "c2"),
        };

        var (result, elided, _, _) = ContextBudget.Apply(msgs, 100, msgs.Length);

        Assert.Equal(1, elided);
        Assert.Equal(new string('s', 150), result[1].Content);
        Assert.Contains("[elided: read_file result, 4000 chars", result[3].Content);
    }

    [Fact]
    public void Apply_NeverElidesAtOrAfterProtectFromIndex()
    {
        var msgs = new[]
        {
            User("u"),
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('a', 400), "c1"),
        };
        //over budget but with index 0 as the only eligible message, a user one, so nothing can be elided.
        var (result, elided, over, _) = ContextBudget.Apply(msgs, 50, protectFromIndex: 1);
        Assert.Equal(0, elided);
        Assert.Same(msgs, result);
        Assert.True(over);               //the over flag reports the budget exceeded even after every possible elision.
    }

    [Fact]
    public void Apply_StillOver_TrueWhenNoToolMessagesButOverBudget()
    {
        var msgs = new[] { User(new string('x', 500)) };
        var (_, elided, over, _) = ContextBudget.Apply(msgs, 100, msgs.Length);
        Assert.Equal(0, elided);
        Assert.True(over);
    }

    [Fact]
    public void Apply_StillOver_FalseAfterElisionBringsItUnderWindow()
    {
        var msgs = new[]
        {
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool(new string('a', 4000), "c1"),
        };
        //estimate 1000 against the 900 limit, so one elision brings it far under 100 percent.
        var (_, elided, over, _) = ContextBudget.Apply(msgs, 1000, msgs.Length);
        Assert.Equal(1, elided);
        Assert.False(over);
    }

    [Fact]
    public void Apply_SkipsShortToolResults_ButElidesLongOnes()
    {
        //eliding a result no longer than its stub grows the request, so the pass skips it without counting. skipping must not stop the pass reaching the long one.
        var msgs = new[]
        {
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool("x", "c1"),
            Assistant(null, new ToolCall("c2", "read_file", "{}")),
            Tool(new string('a', 4000), "c2"),
        };
        var (result, elided, over, _) = ContextBudget.Apply(msgs, 100, msgs.Length);

        Assert.Equal(1, elided);
        Assert.Equal("x", result[1].Content);
        Assert.Equal(new string('a', 300) + "\n[elided: read_file result, 4000 chars, the first 300 shown above — re-run if needed]", result[3].Content);
        Assert.False(over);
        //elision must not change the caller's records.
        Assert.Equal(new string('a', 4000), msgs[3].Content);
    }

    [Fact]
    public void Apply_TerminatesWhenOnlyShortToolResultsExist()
    {
        //when every candidate is shorter than its stub, nothing is rewritten and the pass ends. over stays true, the request cannot shrink any further
        var msgs = new[]
        {
            Assistant(null, new ToolCall("c1", "shell", "{}")),
            Tool("x", "c1"),
            User(new string('p', 4000)),     //the bulk sits in a user message, which elision never rewrites.
        };
        var (result, elided, over, _) = ContextBudget.Apply(msgs, 100, msgs.Length);
        Assert.Equal(0, elided);
        Assert.Equal("x", result[1].Content);
        Assert.True(over);
    }

    [Fact]
    public void Elision_never_touches_an_image_bearing_message()
    {
        //elision must never touch an image-bearing message, stripping the image would blind the model. this test bars widening elision past the tool role
        var img = new ImageRef(@"C:\shots\a.png", 1234, "abc123", "image/png");
        var msgs = new[]
        {
            new ChatMessage("user", "look at this", Images: new[] { img }),
            new ChatMessage("assistant", null, new[] { new ToolCall("c1", "shell", "{}") }),
            new ChatMessage("tool", new string('t', 4000), ToolCallId: "c1"),
            new ChatMessage("user", "and now?"),
        };

        var (result, elided, _, _) = ContextBudget.Apply(msgs, 200, msgs.Length);

        Assert.True(elided > 0, "precondition: the fat tool result must have been elided");
        Assert.Same(img, Assert.Single(result[0].Images!));
        Assert.Equal("look at this", result[0].Content);
    }

    [Fact]
    public void UsedTokens_counts_what_landed_since_the_last_server_reading()
    {
        var convo = new Conversation("you are gatto");
        convo.AddUser("read the file and fix the bug");
        convo.AddAssistant("looking now");

        var usage = new ContextUsageState();
        usage.Record(promptTokens: 10_000, estimateAtRequest: 10_000, messageCount: convo.Count);

        //with nothing appended, the figure equals the server's reading exactly.
        Assert.Equal(10_000, ContextBudget.UsedTokens(convo, usage));

        //the result arrives mid-turn with no new server reading, so the figure must include it.
        convo.AddToolResult("call_1", new ToolResult(new string('x', 70_000)));

        var used = ContextBudget.UsedTokens(convo, usage);
        Assert.NotNull(used);
        Assert.True(used > 10_000, $"the appended result must be counted; got {used}");
        Assert.Equal(10_000 + ContextBudget.GrowthSinceLastRequest(convo, usage), used);
    }

    [Fact]
    public void UsedTokens_is_null_before_any_server_reading()
    {
        var convo = new Conversation("you are gatto");
        convo.AddUser("go");
        Assert.Null(ContextBudget.UsedTokens(convo, new ContextUsageState()));
        Assert.Null(ContextBudget.UsedTokens(convo, null));
    }

    private static ImageRef Pic(string name) => new($@"C:\proj\{name}", 70, name, "image/png");

    private static ChatMessage Read(string name) =>
        new Conversation(null).ImageRecord($"images read this round: {name} (70 bytes)", [Pic(name)], "read_file");

    //a tool's pictures are cut to its line before the frontier, the user's own are never cut, and the line is far shorter than the guards ask
    [Fact]
    public void A_TOOL_READ_IMAGE_BEFORE_THE_FRONTIER_IS_CUT_TO_ITS_LINE_AND_A_TYPED_ONE_IS_NOT()
    {
        var msgs = Rounds(40);
        msgs.Insert(1, Read("a.png"));
        var typed = new ChatMessage("user", "look", Images: [Pic("b.png")]);
        msgs.Insert(2, typed);

        var (first, elided, _, through) = ContextBudget.Apply(msgs, 10_500, msgs.Count);

        Assert.Null(first[1].Images);
        Assert.Equal(("read_file", "images read this round: a.png (70 bytes) — images elided, read_file reads them again"), (first[1].By, first[1].Content));
        Assert.Same(typed, first[2]);
        Assert.True(elided > 1);
        Assert.True(through >= 2);
        Assert.Single(msgs[1].Images!);   //the request copy only, the conversation keeps the picture

        var (again, _, _, throughAgain) = ContextBudget.Apply(msgs, 10_500, msgs.Count, elidedThrough: through, extend: false);
        Assert.Equal(first[1], again[1]);   //the cut repeats byte for byte, so the prefix the server holds stays
        Assert.True(throughAgain >= through);
    }

    [Fact]
    public void ESTIMATE_COUNTS_EACH_PICTURE_BY_THE_CONSTANT()
    {
        var plain = new ChatMessage("user", new string('t', 400));
        var two = plain with { Images = [Pic("a.png"), Pic("b.png")] };

        Assert.Equal(100, ContextBudget.Estimate([plain]));
        Assert.Equal(100 + 2 * ContextBudget.ImageTokensEstimate, ContextBudget.Estimate([two]));
    }

    //what one cut of a 1000-char result takes off a count, its text less its stub's, by the growth ratio
    private static double PerCut(IReadOnlyList<ChatMessage> cut, int at, double growth) => (1000 - cut[at].Content!.Length) / 4.0 * growth;

    //the server's count under the 90% line decides, where the estimate by the ratio would cut
    [Fact]
    public void A_COUNT_UNDER_THE_LINE_CUTS_NOTHING_WHERE_THE_RATIO_WOULD()
    {
        var msgs = Rounds(40);   //about 10000 estimated, twice that by a ratio of 2 against a window of 20000

        var (byRatio, cutByRatio, _, _) = ContextBudget.Apply(msgs, 20_000, msgs.Count, ratio: 2.0);
        var (byCount, cutByCount, stillOver, through) = ContextBudget.Apply(msgs, 20_000, msgs.Count, ratio: 2.0, countTokens: 15_000);

        Assert.True(cutByRatio > 0);
        Assert.Equal((0, 0, false), (cutByCount, through, stillOver));
        Assert.Same(msgs, byCount);
    }

    //a first cut starts on the count where the estimate by the ratio stays under the line, and goes down to 60% of the count less what it saved
    [Fact]
    public void A_COUNT_OVER_THE_LINE_STARTS_A_FIRST_CUT_DOWN_TO_THE_LOWER_LINE()
    {
        var msgs = Rounds(40);   //about 10000 estimated, half of a window of 20000

        var (result, elided, stillOver, _) = ContextBudget.Apply(msgs, 20_000, msgs.Count, countTokens: 18_500);

        Assert.Equal((int)Math.Ceiling((18_500 - 12_000) / PerCut(result, 2, 1.0)), elided);
        Assert.False(stillOver);
    }

    //the still-over flag reads the count on the early return and after the cut, and the newest rounds stay whole
    [Fact]
    public void A_COUNT_OVER_THE_WINDOW_IS_STILL_OVER_AND_THE_NEWEST_ROUNDS_STAY_WHOLE()
    {
        var msgs = Rounds(40);
        var protect = msgs.Count - 6;

        var (_, none, overUncut, _) = ContextBudget.Apply(msgs, 20_000, protect, extend: false, countTokens: 25_000);
        var (result, elided, overCut, _) = ContextBudget.Apply(msgs, 20_000, protect, countTokens: 100_000);

        Assert.Equal((0, true), (none, overUncut));
        Assert.Equal(37, elided);
        Assert.True(overCut);
        Assert.All(result.Skip(protect), m => Assert.DoesNotContain("[elided:", m.Content ?? "", StringComparison.Ordinal));
    }

    //the results below the frontier were stubs in the request the server counted, so cutting them again takes nothing off the count
    [Theory]
    [InlineData(27_100, true)]
    [InlineData(26_900, false)]
    public void THE_RECUT_BELOW_THE_FRONTIER_SAVES_NOTHING_FROM_THE_COUNT(int count, bool extends)
    {
        var msgs = Rounds(80);   //tools at 2, 4 and on, so a frontier of 41 holds twenty of them

        var (result, elided, _, _) = ContextBudget.Apply(msgs, 30_000, msgs.Count, ratio: 2.0, elidedThrough: 41, countTokens: count);

        var more = extends ? (int)Math.Ceiling((count - 18_000) / PerCut(result, 42, 1.0)) : 0;
        Assert.Equal(20 + more, elided);
    }

    //a tool's picture record saves its pictures by the constant, never by the growth ratio, less the line it grows by
    [Fact]
    public void A_CUT_PICTURE_SAVES_ITS_CONSTANT_LESS_ITS_LONGER_LINE()
    {
        var msgs = Rounds(20);
        msgs.Insert(1, Read("a.png"));

        var (result, elided, _, _) = ContextBudget.Apply(msgs, 10_000, msgs.Count, countTokens: 9_000, growthRatio: 3.0);

        var tail = result[1].Content!.Length - msgs[1].Content!.Length;
        var picture = ContextBudget.Saving(msgs[1], result[1], 3.0);
        Assert.Equal(ContextBudget.ImageTokensEstimate - tail / 4.0 * 3.0, picture);
        Assert.Equal(1 + (int)Math.Ceiling((9_000 - picture - 6_000) / PerCut(result, 3, 3.0)), elided);
    }

    //a typed picture is carried anywhere, a tool's only at or past the frontier
    [Fact]
    public void THE_CARRIED_SHAS_ARE_TYPED_ONES_ANYWHERE_AND_TOOL_ONES_AT_OR_PAST_THE_FRONTIER()
    {
        List<ChatMessage> msgs = [new("system", "sys"), Read("a.png"), new("user", "look", Images: [Pic("b.png")]), Read("c.png")];

        var carried = ImageDelivery.CarriedShas(msgs, elidedThrough: 3);

        Assert.Equal(["b.png", "c.png"], carried.Order());
    }
}
