using Gatto.Terminal;

namespace Gatto.Cli;

//reads the keys beside a run that asks for none, and Esc stops the run. every other key is dropped, so none is left to answer a question that comes later
internal sealed class KeyWatch
{
    private const int PollMs = 15;

    private readonly IKeySource _keys;
    private readonly CancellationTokenSource _stop;
    private readonly object _gate = new();
    private readonly Task _loop;
    private bool _paused;
    private volatile bool _ended;

    public KeyWatch(IKeySource keys, CancellationTokenSource stop)
    {
        (_keys, _stop) = (keys, stop);
        _loop = Task.Run(WatchAsync);
    }

    private async Task WatchAsync()
    {
        while (!_ended)
        {
            //outside the lock, what a cancel runs can take its time and a Pause must not wait for it
            if (EscPressed()) _stop.Cancel();
            await Task.Delay(PollMs).ConfigureAwait(false);
        }
    }

    private bool EscPressed()
    {
        var esc = false;
        //don't read without asking first, a blocked read would take the next question's answer
        lock (_gate)
            while (!_paused && !_ended && _keys.KeyAvailable) esc |= _keys.ReadKey().Key == ConsoleKey.Escape;
        return esc;
    }

    //no key is read once this returns, until Resume
    public void Pause()
    {
        lock (_gate) _paused = true;
    }

    public void Resume()
    {
        lock (_gate) _paused = false;
    }

    //no key is read once this completes
    public Task StopAsync()
    {
        _ended = true;
        return _loop;
    }
}
