using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class WorkWordsTests
{
    [Fact]
    public void EACH_OUTCOME_HAS_ITS_WORDS()
    {
        string[] Words(RunRecord run) => [.. run.Turns.Select((_, i) => WorkWords.Outcome(run.Turns, i))];
        Assert.Equal(["done", "not done", "cut at the token cap", "cut after one tool call ran for 10m 0s", "not done"], Words(WorkRecords.Whole()));
        Assert.Equal(["failed: the reply was cut short", "not asked: W1 failed", "cut after nothing came back for 3m 2s", "stopped", "not run"], Words(WorkRecords.Stopped()));
    }

    [Theory]
    [InlineData(nameof(WorkOutcome.NotDone), "not asked: W1 was not done")]
    [InlineData(nameof(WorkOutcome.Cut), "not asked: W1 was cut")]
    [InlineData(nameof(WorkOutcome.Failed), "not asked: W1 failed")]
    public void A_TURN_NOT_ASKED_SAYS_WHAT_CAME_BEFORE_IT(string before, string words) =>
        Assert.Equal(words, WorkWords.Outcome([new TurnRecord("W1", "", Enum.Parse<WorkOutcome>(before)), new TurnRecord("W1b", "", WorkOutcome.NotAsked)], 1));

    [Fact]
    public void THE_ROUND_CAP_HAS_ITS_WORDS() =>
        Assert.Equal("cut at the round cap", WorkWords.Outcome([new TurnRecord("W1", "", WorkOutcome.Cut) { Cut = WorkStop.Rounds }], 0));

    //a letter a turn: D done, N not done, C cut, F failed, S stopped, A not asked, R not run
    [Theory]
    [InlineData("DDNSR", "2 of 3 done, 1 stopped, 1 not run")]
    [InlineData("DDDCF", "3 of 3 done, 1 cut, 1 failed")]
    [InlineData("CRRRR", "1 cut, 4 not run")]
    [InlineData("NADDD", "3 of 4 done, 1 not asked")]
    [InlineData("N", "0 of 1 done")]
    [InlineData("DDDDD", "5 of 5 done")]
    [InlineData("RRRRR", null)]
    [InlineData("", null)]
    public void THE_COUNT_IS_OVER_THE_TURNS_THAT_ENDED_ON_THEIR_OWN(string turns, string? line)
    {
        var order = "DNCFSAR";
        Assert.Equal(line, WorkWords.Count([.. turns.Select(t => new TurnRecord("", "", (WorkOutcome)order.IndexOf(t)))]));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(6.8, "6.8")]
    [InlineData(3, "3")]
    [InlineData(2_824, "2,824")]
    [InlineData(1_234_567.25, "1,234,567.3")]
    public void A_NUMBER_IS_WRITTEN_THE_SAME_ON_EVERY_MACHINE(double value, string text) => Assert.Equal(text, WorkWords.Number(value));
}
