using System.Collections.Concurrent;
using Gatto.Terminal;

namespace Gatto.Tests.Fakes;

//keys a test presses while something else reads them. a read with nothing typed throws, it would block on a console
internal sealed class TypedKeys : IKeySource
{
    private readonly ConcurrentQueue<ConsoleKey> _keys = new();
    private int _asked;

    //how often it was asked for a key, and the keys nobody took
    public int Asked => Volatile.Read(ref _asked);
    public int Left => _keys.Count;

    public void Press(params ConsoleKey[] keys) => Array.ForEach(keys, _keys.Enqueue);

    public bool KeyAvailable
    {
        get
        {
            Interlocked.Increment(ref _asked);
            return !_keys.IsEmpty;
        }
    }

    public ConsoleKeyInfo ReadKey()
    {
        Interlocked.Increment(ref _asked);
        return _keys.TryDequeue(out var key) ? new ConsoleKeyInfo('\0', key, false, false, false) : throw new InvalidOperationException("a read with no key typed");
    }
}
