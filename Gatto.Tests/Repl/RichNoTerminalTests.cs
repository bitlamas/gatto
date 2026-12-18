using Gatto.Core.Loop.Permissions;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//a rich session no person holds the terminal of refuses wild and its key by one line, and nothing turns wild on or writes the grants file
[Collection("e2e")]
public class RichNoTerminalTests
{
    private static readonly ConsoleKeyInfo ShiftTab = new('\t', ConsoleKey.Tab, true, false, false);

    private static RichReplHarness Harness(WildState wild, List<bool> persisted) =>
        new(Path.GetTempPath(), wild: wild, persistWild: persisted.Add, noTerminal: true);

    [Fact]
    public async Task WILD_ALWAYS_IS_REFUSED_AND_NOTHING_IS_PERSISTED()
    {
        var wild = new WildState();
        var persisted = new List<bool>();
        var h = Harness(wild, persisted);
        h.Keys.Line("/wild always").Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw("/wild runs only at a terminal"), h.Written());
        Assert.False(wild.On);
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task THE_WILD_KEY_SAYS_THE_SAME_LINE_AND_LEAVES_WILD_OFF()
    {
        var wild = new WildState();
        var persisted = new List<bool>();
        var h = Harness(wild, persisted);
        var run = h.RunAsync(60_000);
        h.Keys.Line("/nope");
        Assert.True(await h.UntilAsync(() => h.Saw("/nope is not a command"), Waits.Bound), h.Written());

        _ = h.Keys.KeyAvailable;
        h.Keys.Key(ShiftTab);
        Assert.True(await h.UntilAsync(() => h.Saw("/wild runs only at a terminal"), Waits.Bound), h.Written());
        _ = h.Keys.KeyAvailable;
        h.Keys.Line("/quit");
        await run;

        Assert.False(wild.On);
        Assert.Empty(persisted);
    }
}
