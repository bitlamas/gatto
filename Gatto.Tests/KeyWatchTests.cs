using Gatto.Cli;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

public sealed class KeyWatchTests
{
    private static void Looks(TypedKeys keys, int more = 3)
    {
        var from = keys.Asked;
        Waits.Until(() => keys.Asked >= from + more, () => $"asked {keys.Asked - from} times");
    }

    [Fact]
    public async Task ESC_STOPS_THE_RUN_AND_ANOTHER_KEY_IS_DROPPED()
    {
        using var stop = new CancellationTokenSource();
        var keys = new TypedKeys();
        var watch = new KeyWatch(keys, stop);
        keys.Press(ConsoleKey.Enter, ConsoleKey.Q);
        Waits.Until(() => keys.Left == 0, () => $"{keys.Left} keys left");
        Looks(keys);
        Assert.False(stop.IsCancellationRequested);

        //the one after Esc goes too, it would answer the question that comes next
        keys.Press(ConsoleKey.Escape, ConsoleKey.Enter);
        Waits.Until(() => stop.IsCancellationRequested && keys.Left == 0, () => $"{keys.Left} keys left, stopped {stop.IsCancellationRequested}");
        await watch.StopAsync();
    }

    [Fact]
    public async Task NO_KEY_IS_READ_WHILE_IT_IS_PAUSED()
    {
        using var stop = new CancellationTokenSource();
        var keys = new TypedKeys();
        var watch = new KeyWatch(keys, stop);
        Looks(keys);
        watch.Pause();
        var asked = keys.Asked;
        keys.Press(ConsoleKey.Escape);
        await Task.Delay(120);
        Assert.Equal((asked, 1, false), (keys.Asked, keys.Left, stop.IsCancellationRequested));

        watch.Resume();
        Waits.Until(() => stop.IsCancellationRequested, () => $"{keys.Left} keys left");
        await watch.StopAsync();
    }

    [Fact]
    public async Task NO_KEY_IS_READ_AFTER_IT_STOPPED()
    {
        using var stop = new CancellationTokenSource();
        var keys = new TypedKeys();
        var watch = new KeyWatch(keys, stop);
        Looks(keys);
        await watch.StopAsync();
        var asked = keys.Asked;
        keys.Press(ConsoleKey.Escape);
        await Task.Delay(120);
        Assert.Equal((asked, 1, false), (keys.Asked, keys.Left, stop.IsCancellationRequested));
    }
}
