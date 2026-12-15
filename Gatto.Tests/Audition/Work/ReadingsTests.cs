using System.Diagnostics;
using System.Text;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class ReadingsTests
{
    private static ToolCall Shell(string command, string? more = null) => new("", "shell", $"{{\"command\":\"{command}\"{more}}}");

    private static IEnumerable<ToolCall> Times(int turns, params ToolCall[] cycle) => Enumerable.Repeat(cycle, turns).SelectMany(c => c);

    private static ChatMessage Record(params ToolCall[] calls) => new("assistant", null, [.. calls.Select((c, i) => c with { Id = $"{i}" })]);

    private static ChatMessage Result(string text, bool error = false) => new("tool", text, ToolCallId: "0", IsError: error);

    //each record holds a whole turn of the cycle, so the records alone would say one thing over and over
    [Fact]
    public void A_CYCLE_OF_THREE_IN_EVERY_RECORD_IS_COUNTED_BY_ITS_CALLS()
    {
        const string timeout = ",\"timeout_ms\":10000";
        ToolCall[] cycle = [Shell("git grep -n alpha -- one.txt", timeout), Shell("git grep -n beta -- two.txt", timeout), Shell("git grep -n gamma", timeout)];
        List<ChatMessage> messages = [new("user", "find it"), Record(new ToolCall("", "glob", "{}"))];
        for (var i = 0; i < 16; i++) messages.AddRange([Record(cycle), Result("one.txt:4"), Result("two.txt:9"), Result("exit 1", error: true)]);
        Assert.Equal(new CallCycle(3, 16, 1), Readings.Cycle(Transcript(messages)));
    }

    //the turns are split over the records and the last one is left partial, and one call's answer changes on the way
    [Fact]
    public void A_CYCLE_OF_FOUR_SPLIT_OVER_RECORDS_IS_COUNTED_BY_ITS_WHOLE_TURNS()
    {
        var (a, b, c, d) = (Shell("dotnet build"), Shell("dotnet test"), Shell("git status"), Shell("git diff"));
        List<ChatMessage> messages = [new("user", "fix it")];
        for (var i = 0; i < 49; i++)
        {
            messages.AddRange([Record(a, b), Result("built"), Result("failed", error: true), Record(c), Result(i % 2 == 0 ? "clean" : "1 file changed")]);
            if (i < 48) messages.AddRange([Record(d), Result("")]);
        }
        Assert.Equal(195, Transcript(messages).Count);
        Assert.Equal(new CallCycle(4, 48, 1), Readings.Cycle(Transcript(messages)));
    }

    //the page leaves the check's loop out, so every turn the check calls one needs a cycle to show. all the orders of three calls, up to nine of them
    [Fact]
    public void EVERY_LOOP_THE_CHECK_SEES_IS_A_CYCLE_HERE()
    {
        ToolCall[] kinds = [Shell("a"), Shell("b"), new("", "shell", "not json")];
        var loops = 0;
        for (var length = 3; length <= 9; length++)
            for (var order = 0; order < (int)Math.Pow(3, length); order++)
            {
                ToolCall[] calls = [.. Enumerable.Range(0, length).Select(i => kinds[order / (int)Math.Pow(3, i) % 3])];
                if (!Grader.ShapesOf([Record(calls)], new TurnResult(default, null, null, 1, null), ["shell"], invented: false).Contains(FailureShape.RepeatLoop)) continue;
                loops++;
                Assert.True(Readings.Cycle(calls) is not null, string.Join(' ', calls.Select(c => c.ArgumentsJson)));
            }
        Assert.True(loops > 1_000);
    }

    [Fact]
    public void THE_LONGEST_OF_SEVERAL_RUNS_IS_TOLD_WITH_THEIR_COUNT()
    {
        ToolCall Grep(string glob) => new("", "grep", $"{{\"glob\":\"{glob}\",\"pattern\":\"Example\"}}");
        ToolCall[] calls = [.. Times(358, Grep("**/a.txt")), new("", "grep", "{\"pattern\":\"Example\"}"), .. Enumerable.Range(0, 5).Select(i => Grep($"{i}")),
            .. Times(21, Grep("**/b.txt")), Grep("**/c.txt"), .. Times(62, Grep("**/a.txt"))];
        Assert.Equal(new CallCycle(1, 358, 3), Readings.Cycle(calls));
        Assert.Equal(new CallCycle(1, 358, 3), Readings.Cycle(calls.Reverse()));
    }

    [Fact]
    public void THE_FIRST_OF_TWO_EQUAL_RUNS_IS_TOLD()
    {
        var (a, b, c) = (Shell("a"), Shell("b"), Shell("c"));
        Assert.Equal(new CallCycle(2, 3, 2), Readings.Cycle([.. Times(3, a, b), .. Times(6, c)]));
        Assert.Equal(new CallCycle(1, 6, 2), Readings.Cycle([.. Times(6, c), .. Times(3, a, b)]));
    }

    [Theory]
    [InlineData(6, 3, true)]
    [InlineData(6, 2, false)]
    [InlineData(7, 3, false)]
    [InlineData(5, 3, true)]
    [InlineData(2, 2, false)]
    [InlineData(1, 3, true)]
    [InlineData(1, 2, false)]
    public void A_CYCLE_HAS_AT_MOST_SIX_CALLS_AND_AT_LEAST_THREE_TURNS(int period, int turns, bool found)
    {
        ToolCall[] calls = [.. Times(turns, [.. Enumerable.Range(0, period).Select(i => Shell($"step {i}"))])];
        Assert.Equal(found ? new CallCycle(period, turns, 1) : null, Readings.Cycle(calls));
        //one call short of the last turn
        if (turns == 3) Assert.Null(Readings.Cycle(calls[..^1]));
    }

    [Fact]
    public void CALLS_THAT_DIFFER_ARE_NO_CYCLE()
    {
        Assert.Null(Readings.Cycle([]));
        Assert.Null(Readings.Cycle(Enumerable.Range(0, 5).Select(i => Shell($"{i}"))));
        Assert.Null(Readings.Cycle([Shell("a"), new ToolCall("", "grep", "{\"command\":\"a\"}"), Shell("a")]));
    }

    [Theory]
    [InlineData("{\"a\":1,\"b\":[2,3]}", "{ \"b\": [2, 3], \"a\": 1 }", true)]
    [InlineData("{\"a\":1}", "{\"a\":\"1\"}", false)]
    [InlineData("{\"a\":[1,2]}", "{\"a\":[2,1]}", false)]
    [InlineData("{\"a\":1}", "{\"a\":1,\"b\":null}", false)]
    [InlineData("{\"a\":", "{\"a\":", true)]
    [InlineData("{\"a\":", "{\"a\": ", false)]
    public void ARGUMENTS_ARE_COMPARED_AS_VALUES(string a, string b, bool same)
    {
        Assert.Equal(same, Readings.Same(new("1", "shell", a), new("2", "shell", b)));
        Assert.Equal(same, Readings.Same(new("1", "shell", b), new("2", "shell", a)));
        Assert.False(Readings.Same(new("1", "shell", a), new("1", "grep", a)));
        Assert.Equal(same ? new CallCycle(1, 3, 1) : null, Readings.Cycle([new("", "shell", a), new("", "shell", b), new("", "shell", a)]));
    }

    private static IReadOnlyList<ToolCall> Transcript(IReadOnlyList<ChatMessage> messages) => [.. Gatto.Roles.Audition.Transcript.AllCalls(messages)];

    //invented words that don't come round, as many characters as asked
    private static string Prose(int length, int seed)
    {
        var (random, text) = (new Random(seed), new StringBuilder());
        while (text.Length < length)
        {
            for (var i = random.Next(2, 9); i > 0; i--) text.Append((char)('a' + random.Next(26)));
            text.Append(random.Next(12) == 0 ? '\n' : ' ');
        }
        return text.ToString(0, length);
    }

    private static string Over(string block, int span) => string.Concat(Enumerable.Repeat(block, span / block.Length + 1))[..span];

    //the last copy is cut partway in both
    [Theory]
    [InlineData(15_000, 2_824, 19_203, 6.8)]
    [InlineData(11_693, 1_311, 4_851, 3.7)]
    [InlineData(4_000, 19, 3_547, 186.7)]
    [InlineData(4_000, 8_774, 31_586, 3.6)]
    public void TEXT_THAT_ENDS_IN_ONE_BLOCK_IS_FOUND_WITH_ITS_COUNT(int before, int block, int span, double times)
    {
        //a mark before the block, or the prose could by chance run on into it
        var found = Readings.RepeatAtEnd(Prose(before, 1) + "#" + Over(Prose(block, 2), span));
        Assert.Equal(new TextRepeat(block, span), found);
        Assert.Equal(times, found!.Times);
    }

    [Fact]
    public void ONE_CHARACTER_OVER_AND_OVER_IS_A_BLOCK() =>
        Assert.Equal(new TextRepeat(1, 2_000), Readings.RepeatAtEnd("a line of dashes\n" + new string('-', 2_000)));

    [Theory]
    [InlineData(2_000, true)]
    [InlineData(1_999, false)]
    public void A_REPEAT_COVERS_TWO_THOUSAND_CHARACTERS(int span, bool found) =>
        Assert.Equal(found, Readings.RepeatAtEnd(Prose(5_000, 3) + "#" + Over("over and out. ", span)) is not null);

    [Theory]
    [InlineData(3_000, true)]
    [InlineData(2_999, false)]
    [InlineData(2_900, false)]
    public void A_BLOCK_STANDS_THREE_WHOLE_TIMES(int span, bool found) =>
        Assert.Equal(found, Readings.RepeatAtEnd(Prose(5_000, 4) + "#" + Over(Prose(1_000, 5), span)) is not null);

    [Fact]
    public void TEXT_THAT_ENDS_IN_NO_BLOCK_IS_NOT_FOUND()
    {
        Assert.Null(Readings.RepeatAtEnd(""));
        Assert.Null(Readings.RepeatAtEnd(Prose(15_000, 6)));
        //digits and separators, much alike and never the same again
        var random = new Random(7);
        var digits = string.Concat(Enumerable.Range(0, 1_000).Select(_ => $"{random.Next(10)}|"))[..1_908];
        Assert.Null(Readings.RepeatAtEnd("the table is\n" + digits));
        Assert.Null(Readings.RepeatAtEnd(Prose(2_000, 8) + digits));
        //one character short, and the character before it fits a block of three by chance
        Assert.Null(Readings.RepeatAtEnd(Prose(5_000, 12) + "#a" + Over("ab", 1_999)));
        //the block is left behind, and only the end of a text is read
        Assert.Null(Readings.RepeatAtEnd(Over("over and out. ", 9_000) + Prose(400, 9)));
    }

    //a search that starts again at each place would need minutes for these
    [Fact]
    public void A_LONG_TEXT_IS_ANSWERED_AT_ONCE()
    {
        var clock = Stopwatch.StartNew();
        Assert.Null(Readings.RepeatAtEnd(Prose(300_000, 10)));
        Assert.Null(Readings.RepeatAtEnd("b" + new string('a', 1_000) + string.Concat(Enumerable.Repeat(new string('a', 1_000) + "b", 2)) + new string('c', 1) + Prose(295_000, 11)));
        Assert.Equal(new TextRepeat(100_000, 300_000), Readings.RepeatAtEnd(Over(new string('a', 99_999) + "b", 300_000)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

    [Fact]
    public void EACH_THING_SEEN_IS_ONE_SENTENCE()
    {
        Assert.Empty(Readings.Words(null));
        Assert.Empty(Readings.Words(new TurnReadings()));
        Assert.Equal(["the same call, 358 times in a row, the longest of 3 such runs", "the reasoning ended in one block of 2,824 characters, 6.8 times in a row"],
            Readings.Words(new TurnReadings(new CallCycle(1, 358, 3), new TextRepeat(2_824, 19_203))));
        Assert.Equal(["the same 3 calls, 16 times in a row", "the answer ended in one block of 1 character, 2,000 times in a row"],
            Readings.Words(new TurnReadings(new CallCycle(3, 16, 1), Answer: new TextRepeat(1, 2_000))));
        Assert.Equal(["the arguments of a write_file call ended in one block of 19 characters, 186.7 times in a row"],
            Readings.Words(new TurnReadings(Call: new CallRepeat("write_file", new TextRepeat(19, 3_547)))));
    }
}
