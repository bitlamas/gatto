using Gatto.Core.Client;

namespace Gatto.Tests.Fakes;

public sealed class FakeChatClient : IChatClient
{
    //a queued turn is either a StreamEvent array or an exception that fails the next call
    private readonly Queue<object> _turns = new();
    public List<ChatRequest> Requests { get; } = new();
    public void EnqueueTurn(params StreamEvent[] events) => _turns.Enqueue(events);

    //the next StreamAsync call throws, and the request is recorded first like a real client that fails after sending
    public void EnqueueThrow(Exception ex) => _turns.Enqueue(ex);

    //milliseconds to hold before the first event (zero keeps tests instant), and the only way to make a finished purr line visible
    public int FirstEventDelayMs { get; set; }

    //called after each request is recorded, so a waiting test wakes on the request
    public Action? OnRequest { get; set; }

    //awaited once, before the next turn's first event, so a test holds a turn open on its own condition. both holds end with the turn's token, so a test whose stages stall fails at its bound and never hangs the suite
    private Func<CancellationToken, Task>? _hold;
    public Func<CancellationToken, Task>? HoldNextTurn { get => _hold; set => _hold = value; }

    //awaited once, after the next turn's first event, so a test holds a prose block open mid-reply
    private Func<CancellationToken, Task>? _holdAfterFirst;
    public Func<CancellationToken, Task>? HoldAfterFirstEvent { get => _holdAfterFirst; set => _holdAfterFirst = value; }

    public async IAsyncEnumerable<StreamEvent> StreamAsync(ChatRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        //the hold is taken before the request is announced, since a test that wakes on the request may set the next one at once
        var hold = _turns.TryPeek(out var next) && next is Exception ? null : Interlocked.Exchange(ref _hold, null);
        Requests.Add(request);
        OnRequest?.Invoke();
        var turn = _turns.Dequeue();
        if (turn is Exception ex) throw ex;
        if (hold is not null) await hold(ct).WaitAsync(ct);
        if (FirstEventDelayMs > 0) await Task.Delay(FirstEventDelayMs, ct);
        var first = true;
        foreach (var e in (StreamEvent[])turn)
        {
            ct.ThrowIfCancellationRequested();
            yield return e;
            if (first && Interlocked.Exchange(ref _holdAfterFirst, null) is { } after) await after(ct).WaitAsync(ct);
            first = false;
        }
        await Task.CompletedTask;
    }
}
