using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;

namespace Gatto.Roles.Audition.Work;

//watches one turn of a work task and cuts it by cancelling its token. a turn is many rounds, each one request with its own count from the server
internal sealed class WorkWatchdog : ITurnObserver, IDisposable
{
    private readonly WorkLimits _limits;
    private readonly CancellationTokenSource _cts;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Lock _gate = new();   //the clock fires on a thread of its own

    private int _completed;         //tokens of the rounds that ended
    private int _inFlight;          //deltas of the round running
    private bool _roundHadUsage;
    private int _rounds;

    private WorkStop _stop;
    private WorkStop _armedFor;     //what a cut by the clock is called, which depends on what armed it
    private TimeSpan _allowance;
    private long _armedAt;
    private TimeSpan _waited;
    private bool _closed;

    //the clock starts here, a model that never sends a first token has no event to start it
    public WorkWatchdog(WorkLimits limits, CancellationTokenSource cts, TimeProvider? clock = null)
    {
        _limits = limits;
        _cts = cts;
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => Expire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Arm(limits.FirstToken, WorkStop.Stall);
    }

    public WorkStop Stop { get { lock (_gate) return _stop; } }

    //how long nothing came back, or how long the tool call had run, zero when the clock made no cut
    public TimeSpan Waited { get { lock (_gate) return _waited; } }

    public int Generated { get { lock (_gate) return _completed + _inFlight; } }

    public int Rounds { get { lock (_gate) return _rounds; } }

    //characters and not deltas, a server may send a call's arguments in larger pieces than text
    public long TextChars { get; private set; }
    public long ReasoningChars { get; private set; }
    public long CallChars { get; private set; }

    public void OnTextDelta(string text)
    {
        TextChars += text.Length;
        Tick();
    }

    public void OnReasoningDelta(string text)
    {
        ReasoningChars += text.Length;
        Tick();
    }

    public void OnToolCallDelta(string? name = null, string? partialArguments = null, int index = 0)
    {
        CallChars += (name?.Length ?? 0) + (partialArguments?.Length ?? 0);
        Tick();
    }

    //a long read is not a stall while the server reports it
    public void OnPromptProgress(long total, long processed) => Arm(_limits.FirstToken, WorkStop.Stall);

    public void OnToolCallStart(ToolCall call) => Arm(_limits.Tool, WorkStop.Tool);

    //the next request reads its prompt again, so it gets the first token's allowance
    public void OnToolResult(ToolCall call, ToolResult result) => Arm(_limits.FirstToken, WorkStop.Stall);

    //the server's own count replaces the deltas of its round. don't compare here, the answer it counts has already arrived
    public void OnUsage(Usage usage)
    {
        lock (_gate)
        {
            _completed += usage.CompletionTokens;
            _inFlight = 0;
            _roundHadUsage = true;
        }
    }

    //once per round that holds calls, before its calls run
    public void OnToolCallsRecorded(IReadOnlyList<ToolCall> calls)
    {
        bool over;
        lock (_gate)
        {
            if (!_roundHadUsage)
            {
                _completed += _inFlight;
                _inFlight = 0;
            }
            _roundHadUsage = false;
            over = ++_rounds >= _limits.Rounds && Claim(WorkStop.Rounds);
        }
        if (over) Cancel();
    }

    public void OnWarning(string message) { }

    public void Dispose()
    {
        lock (_gate) _closed = true;
        _timer.Dispose();
    }

    private void Tick()
    {
        bool over;
        lock (_gate) over = _completed + ++_inFlight > _limits.TokenCap && Claim(WorkStop.Tokens);
        if (over) Cancel();
        else Arm(_limits.Stall, WorkStop.Stall);
    }

    private void Arm(TimeSpan allowance, WorkStop kind)
    {
        lock (_gate)
        {
            if (_stop != WorkStop.None || _closed) return;
            (_allowance, _armedFor, _armedAt) = (allowance, kind, _clock.GetTimestamp());
            _timer.Change(allowance, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expire()
    {
        lock (_gate)
        {
            var waited = _clock.GetElapsedTime(_armedAt);
            if (waited < _allowance)
            {
                //an event armed the clock again while this one fired, or the system's timer fired some ms early
                if (!_closed) _timer.Change(_allowance - waited + TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                return;
            }
            if (!Claim(_armedFor)) return;
            _waited = waited;
        }
        Cancel();
    }

    //the first cut names the turn's end. a token someone else cancelled (esc) or a turn that ended is no cut
    private bool Claim(WorkStop kind)
    {
        if (_stop != WorkStop.None || _closed || _cts.IsCancellationRequested) return false;
        _stop = kind;
        return true;
    }

    //outside the lock, a callback on the token runs here
    private void Cancel()
    {
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }   //the turn ended first
        catch (AggregateException) { }        //a callback threw and the cancel still happened
    }
}
