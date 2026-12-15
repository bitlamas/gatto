using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Gatto.Roles.Audition.Work;

//every value a run draws comes from here, from one seed, so a run's record can name the seed and the same material comes back
internal sealed class Draw(Int128 seed, string name = "")
{
    //how many times a generator may miss its own constraint before that is a defect in the generator
    private const int Tries = 50;

    //no y, z or w and no ll, ng or ch, which some cultures sort elsewhere, and Sort-Object follows the culture
    private static readonly string[] Syllables =
    [
        "bel", "bam", "bok", "bus", "dal", "dem", "dok", "dur", "fel", "fen", "fim", "fos", "kam", "kel", "kir", "kos", "mal", "mek",
        "mir", "mon", "pal", "pek", "pil", "pos", "tam", "tek", "til", "tor", "tus", "vam", "vek", "vil", "vor", "vus",
    ];

    private const string TokenLetters = "abcdefghijklmnopqrstuvwxyz0123456789";

    //a keyed hash and not System.Random, whose seed can be found again by trying each one against a value the model was shown
    private readonly byte[] _key = HMACSHA256.HashData(Bytes(seed), Encoding.UTF8.GetBytes(name));
    private byte[] _block = [];
    private int _used;
    private long _blocks;

    //a seed for a run, too large to find by trying. never negative, a person reads it in the record
    public static Int128 NewSeed() => BinaryPrimitives.ReadInt128LittleEndian(RandomNumberGenerator.GetBytes(16)) & Int128.MaxValue;

    //one stream per task and purpose, so what one task draws never depends on what was drawn before it
    public static Draw Stream(Int128 seed, string name) => new(seed, name);

    //min counts and max does not
    public int Next(int min, int max)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(min, max);
        if (_used == _block.Length) (_block, _used) = (HMACSHA256.HashData(_key, Bytes(_blocks++)), 0);
        var drawn = BinaryPrimitives.ReadUInt64LittleEndian(_block.AsSpan(_used));
        _used += sizeof(ulong);
        return (int)(min + (long)(drawn % (ulong)((long)max - min)));
    }

    public T Pick<T>(IReadOnlyList<T> items) => items[Next(0, items.Count)];

    //a new array, the source keeps its order
    public T[] Shuffle<T>(IEnumerable<T> items)
    {
        T[] all = [.. items];
        for (var i = all.Length - 1; i > 0; i--)
        {
            var j = Next(0, i + 1);
            (all[i], all[j]) = (all[j], all[i]);
        }
        return all;
    }

    //an invented name, two or three syllables
    public string Handle() => string.Concat(Enumerable.Range(0, Next(2, 4)).Select(_ => Pick(Syllables)));

    //all different and none inside another, a search for one must not find the other
    public IReadOnlyList<string> Handles(int count) =>
        Until(() => Enumerable.Range(0, count).Select(_ => Handle()).ToArray(),
            all => !all.Where((a, i) => all.Where((b, j) => i != j && b.Contains(a, StringComparison.Ordinal)).Any()).Any());

    //what a service asks for as its key
    public string Token() => string.Concat(Enumerable.Range(0, 32).Select(_ => TokenLetters[Next(0, TokenLetters.Length)]));

    //draws again until the constraint holds. a generator that can't meet its own constraint throws, it never keeps a run waiting
    public static T Until<T>(Func<T> make, Func<T, bool> holds)
    {
        for (var i = 0; i < Tries; i++)
        {
            var made = make();
            if (holds(made)) return made;
        }
        throw new InvalidOperationException($"a drawn value missed its constraint {Tries} times");
    }

    private static byte[] Bytes(Int128 number)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt128LittleEndian(bytes, number);
        return bytes;
    }
}
