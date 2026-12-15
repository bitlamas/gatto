using System.Globalization;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public class DrawTests
{
    private static readonly string[] Streams = ["W1", "W1.hidden", "W1b.hidden", "W2", "W3", "W3.second", "W4"];

    private static int[] Numbers(Draw draw) => [.. Enumerable.Range(0, 20).Select(_ => draw.Next(0, 1_000_000))];

    [Fact]
    public void EVERY_HANDLE_IS_LOWER_CASE_LETTERS_AND_NOTHING_ELSE()
    {
        for (var seed = 0; seed < 500; seed++)
        {
            var draw = new Draw(seed);
            for (var i = 0; i < 20; i++) Assert.Matches("^[a-z]+$", draw.Handle());
        }
    }

    //these cultures sort a letter or a pair of letters away from its ordinal place
    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("cy-GB")]
    [InlineData("da-DK")]
    [InlineData("es-ES")]
    [InlineData("et-EE")]
    [InlineData("hu-HU")]
    [InlineData("lt-LT")]
    [InlineData("sq-AL")]
    [InlineData("sv-SE")]
    [InlineData("tr-TR")]
    [InlineData("vi-VN")]
    public void HANDLES_SORT_THE_SAME_IN_EVERY_CULTURE(string culture)
    {
        var draw = new Draw(7);
        var handles = Enumerable.Range(0, 2_000).Select(_ => draw.Handle()).Distinct(StringComparer.Ordinal).ToArray();
        Assert.Equal(handles.Order(StringComparer.Ordinal), handles.Order(StringComparer.Create(new CultureInfo(culture), ignoreCase: true)));
    }

    [Fact]
    public void NO_HANDLE_DRAWN_WITH_OTHERS_STANDS_INSIDE_ONE_OF_THEM()
    {
        for (var seed = 0; seed < 500; seed++)
        {
            var handles = new Draw(seed).Handles(12);
            Assert.Equal(12, handles.Count);
            Assert.All(handles, a => Assert.Single(handles, b => b.Contains(a, StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void A_TOKEN_IS_LONG_AND_DRAWN()
    {
        var tokens = Enumerable.Range(0, 200).Select(seed => new Draw(seed).Token()).ToArray();
        Assert.All(tokens, t => Assert.Matches("^[a-z0-9]{32}$", t));
        Assert.Equal(tokens.Length, tokens.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_SHUFFLE_KEEPS_EVERY_ITEM_AND_LEAVES_THE_SOURCE_ALONE()
    {
        int[] source = [.. Enumerable.Range(0, 30)];
        var shuffled = new Draw(3).Shuffle(source);
        Assert.Equal(Enumerable.Range(0, 30), source);
        Assert.NotEqual(source, shuffled);
        Assert.Equal(source, shuffled.Order());
    }

    [Fact]
    public void A_PICK_REACHES_EVERY_ITEM()
    {
        var draw = new Draw(5);
        string[] items = ["a", "b", "c", "d"];
        Assert.Equal(items, Enumerable.Range(0, 200).Select(_ => draw.Pick(items)).Distinct().Order());
    }

    [Fact]
    public void A_DRAW_THAT_NEVER_HOLDS_THROWS_AFTER_50_TRIES()
    {
        var made = 0;
        Assert.Throws<InvalidOperationException>(() => Draw.Until(() => ++made, _ => false));
        Assert.Equal(50, made);
    }

    [Fact]
    public void A_DRAW_THAT_HOLDS_AT_THE_50TH_TRY_IS_RETURNED()
    {
        var made = 0;
        Assert.Equal(50, Draw.Until(() => ++made, n => n == 50));
        Assert.Equal(50, made);
    }

    [Fact]
    public void A_DRAW_THAT_HOLDS_AT_ONCE_IS_MADE_ONCE()
    {
        var made = 0;
        Assert.Equal(1, Draw.Until(() => ++made, _ => true));
        Assert.Equal(1, made);
    }

    [Fact]
    public void ONE_SEED_AND_ONE_NAME_GIVE_THE_SAME_DRAWS_TWICE()
    {
        foreach (var name in Streams)
            Assert.Equal(Numbers(Draw.Stream(41, name)), Numbers(Draw.Stream(41, name)));
    }

    [Fact]
    public void EVERY_NAME_AND_EVERY_RUN_HAS_A_STREAM_OF_ITS_OWN()
    {
        var drawn = new[] { 0, 41, 42, int.MaxValue }.SelectMany(seed => Streams.Select(name => string.Join(' ', Numbers(Draw.Stream(seed, name))))).ToArray();
        Assert.Equal(drawn.Length, drawn.Distinct(StringComparer.Ordinal).Count());
    }

    //a draw that changes per process would pass every other test here, since each of them compares inside one process
    [Fact]
    public void A_STREAM_IS_THE_SAME_IN_EVERY_PROCESS()
    {
        Assert.Equal([372_931, 192_827, 969_778, 483_859, 85_042, 919_939], Numbers(Draw.Stream(41, "W3.second"))[..6]);
    }

    //a seed short enough to try gives back every answer of its run from one value the model was shown
    [Fact]
    public void A_RUNS_SEED_IS_TOO_LARGE_TO_TRY()
    {
        var seeds = Enumerable.Range(0, 200).Select(_ => Draw.NewSeed()).ToArray();
        Assert.Equal(seeds.Length, seeds.Distinct().Count());
        Assert.All(seeds, s => Assert.True(s >= 0));
        for (var bit = 0; bit < 127; bit++) Assert.Contains(seeds, s => (s >> bit & 1) == 1);
    }

    [Fact]
    public void EVERY_BIT_OF_THE_SEED_CHANGES_WHAT_IS_DRAWN()
    {
        var plain = Numbers(Draw.Stream(41, "W4"));
        for (var bit = 0; bit < 127; bit++) Assert.NotEqual(plain, Numbers(Draw.Stream(41 ^ (Int128.One << bit), "W4")));
    }

    [Fact]
    public void A_DRAW_REACHES_BOTH_ENDS_AND_NEVER_THE_MAX()
    {
        var draw = new Draw(9);
        Assert.Equal([-2, -1, 0, 1], Enumerable.Range(0, 300).Select(_ => draw.Next(-2, 2)).Distinct().Order());
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Next(3, 3));
    }
}
