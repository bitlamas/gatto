namespace Gatto.Tests.Audition.Work;

//a clock the test turns by hand. its timers fire inside Advance, in the order they come due
internal sealed class HandClock : TimeProvider
{
    private readonly List<HandTimer> _timers = [];
    private long _ticks = new DateTimeOffset(3000, 1, 2, 9, 0, 0, TimeSpan.Zero).Ticks;

    public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Volatile.Read(ref _ticks);

    private int _sets;

    //how often a timer was set, read by a test that has to turn the clock after another thread set one
    public int Sets => Volatile.Read(ref _sets);

    public void Advance(TimeSpan by)
    {
        var until = Volatile.Read(ref _ticks) + by.Ticks;
        while (true)
        {
            HandTimer? next;
            lock (_timers)
            {
                next = _timers.Where(t => t.Due <= until).MinBy(t => t.Due);
                if (next is null) break;
                Volatile.Write(ref _ticks, Math.Max(next.Due!.Value, Volatile.Read(ref _ticks)));
                next.Due = null;
            }
            next.Fire();
        }
        Volatile.Write(ref _ticks, until);
    }

    //every timer fires now and the clock stays, as the system's do when they come some ms early
    public void FireEarly()
    {
        HandTimer[] all;
        lock (_timers)
        {
            all = [.. _timers.Where(t => t.Due is not null)];
            foreach (var timer in all) timer.Due = null;
        }
        foreach (var timer in all) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new HandTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_timers) _timers.Add(timer);
        return timer;
    }

    private sealed class HandTimer(HandClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._timers) Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
            Interlocked.Increment(ref clock._sets);
            return true;
        }

        public void Dispose() { lock (clock._timers) { Due = null; clock._timers.Remove(this); } }

        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
