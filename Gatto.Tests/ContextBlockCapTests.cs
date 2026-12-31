using Gatto.Core.Home;

namespace Gatto.Tests;

//the cap on one extension's block, whole lines dropped from the end and counted in one line inside the cap
public class ContextBlockCapTests
{
    private static string X(int n) => new('x', n);

    [Fact]
    public void A_BLOCK_AT_THE_CAP_IS_SENT_AS_WRITTEN()
    {
        var text = X(ContextBlocks.Cap - 1) + "\n";
        Assert.Same(text, ContextBlocks.Capped(text));
    }

    [Fact]
    public void NULL_AND_WHITESPACE_ARE_NO_BLOCK()
    {
        Assert.Null(ContextBlocks.Capped(null));
        Assert.Null(ContextBlocks.Capped(""));
        Assert.Null(ContextBlocks.Capped(" \r\n\t"));
        Assert.Null(ContextBlocks.Capped(new string('\n', ContextBlocks.Cap + 1)));
    }

    [Fact]
    public void ONE_CHARACTER_OVER_DROPS_WHOLE_LINES_AND_COUNTS_THEM()
    {
        //eighty lines of fifty characters with their line ends, and one more character on the last
        var lines = Enumerable.Repeat(X(49), 79).Append(X(51)).ToArray();
        var text = string.Join("\n", lines);
        Assert.Equal(ContextBlocks.Cap + 1, text.Length);

        var cut = ContextBlocks.Capped(text)!;

        Assert.True(cut.Length <= ContextBlocks.Cap);
        var kept = cut.Split('\n');
        Assert.All(kept[..^1], l => Assert.Equal(X(49), l));
        Assert.Equal(ContextBlocks.DroppedLine(lines.Length - (kept.Length - 1)), kept[^1]);
    }

    [Fact]
    public void THE_COUNT_LINE_READS_AS_WRITTEN_FOR_ONE_LINE_AND_FOR_MORE()
    {
        Assert.Equal("[1 line was dropped from the end of this block]", ContextBlocks.DroppedLine(1));
        Assert.Equal("[12 lines were dropped from the end of this block]", ContextBlocks.DroppedLine(12));
    }

    [Fact]
    public void A_SINGLE_LINE_OVER_THE_CAP_IS_DROPPED_WHOLE() =>
        Assert.Equal(ContextBlocks.DroppedLine(1), ContextBlocks.Capped(X(5000)));

    [Fact]
    public void A_LONG_LINE_IN_THE_MIDDLE_TAKES_EVERY_LINE_AFTER_IT() =>
        Assert.Equal("first\n" + ContextBlocks.DroppedLine(3), ContextBlocks.Capped("first\n" + X(5000) + "\nthird\nfourth"));

    [Fact]
    public void A_LAST_NEWLINE_IS_NOT_A_DROPPED_LINE() =>
        Assert.Equal(X(3950) + "\n" + ContextBlocks.DroppedLine(1), ContextBlocks.Capped(X(3950) + "\n" + X(51) + "\n"));

    [Fact]
    public void OVER_THE_CAP_BY_ITS_LAST_NEWLINE_ALONE_KEEPS_EVERY_LINE() =>
        Assert.Equal(X(ContextBlocks.Cap), ContextBlocks.Capped(X(ContextBlocks.Cap) + "\n"));

    //the longest run that fits, so one more line under the same rule would pass the cap
    [Theory]
    [InlineData(4000)]
    [InlineData(100_000)]
    public void THE_COUNT_LINE_IS_INSIDE_THE_CAP_AND_NO_LINE_MORE_WOULD_FIT(int lines)
    {
        var cut = ContextBlocks.Capped(string.Join("\n", Enumerable.Repeat("x", lines)))!;

        var kept = cut.Split('\n').Length - 1;
        Assert.Equal(string.Join("\n", Enumerable.Repeat("x", kept)) + "\n" + ContextBlocks.DroppedLine(lines - kept), cut);
        Assert.True(cut.Length <= ContextBlocks.Cap);
        Assert.True(2 * (kept + 1) + ContextBlocks.DroppedLine(lines - kept - 1).Length > ContextBlocks.Cap);
    }
}
