namespace Gatto.Tests.Census;

//the launch refusal is gated on another model's server the pick set aside, where no start follows, and exits non-zero. the mismatch is computed once
public class LaunchRefusalCensusTests
{
    private static string Source() => File.ReadAllText(
        Path.Combine(SourceTree.RepoRoot(), "Gatto", "Cli", "GattoApp.cs"));

    [Fact]
    public void THE_REFUSAL_IS_GATED_ON_A_SET_ASIDE_SERVER_AND_EXITS()
    {
        var src = Source();

        //an else of the start, so a launch that can start its own model never reaches it
        const string gate = "else if (rival is not null && state.Model is not null";
        Assert.Contains(gate, src, StringComparison.Ordinal);

        //the refusal must exit rather than fall through into a session that would answer as another model
        var at = src.IndexOf(gate, StringComparison.Ordinal);
        var block = src[at..(at + 400)];
        Assert.Contains("ServeNotice.NotServedHolds(", block, StringComparison.Ordinal);
        Assert.Contains("return 1;", block, StringComparison.Ordinal);
    }

    //compute the mismatch once, a second probe call could answer differently and gatto would refuse one server while charting another
    [Fact]
    public void THE_MISMATCH_IS_COMPUTED_ONCE_AND_SHARED()
    {
        var src = Source();
        const string call = "ModelSwitch.DescribeProbe(state.Model, launchLoaded, modelsDir)";

        Assert.Equal(1, Occurrences(src, call));
        //the count of one means nothing unless the counter can see a second call
        Assert.Equal(2, Occurrences(src + "\n// " + call + "\n", call));
    }

    private static int Occurrences(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
