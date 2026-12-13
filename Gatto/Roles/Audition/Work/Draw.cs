using System.Text;

namespace Gatto.Roles.Audition.Work;

//every value a run draws comes from here, from one seed, so a run's record can name the seed and the same material comes back
internal sealed class Draw(int seed)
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

    private readonly Random _random = new(seed);

    public int Seed { get; } = seed;

    //one stream per task and purpose, so what one task draws never depends on what was drawn before it
    public static Draw Stream(int seed, string name) => new(unchecked(seed ^ (int)Fnv(name)));

    //min counts and max does not
    public int Next(int min, int max) => _random.Next(min, max);

    public T Pick<T>(IReadOnlyList<T> items) => items[_random.Next(items.Count)];

    //a new array, the source keeps its order
    public T[] Shuffle<T>(IEnumerable<T> items)
    {
        T[] all = [.. items];
        _random.Shuffle(all);
        return all;
    }

    //an invented name, two or three syllables
    public string Handle() => string.Concat(Enumerable.Range(0, Next(2, 4)).Select(_ => Pick(Syllables)));

    //all different and none inside another, a search for one must not find the other
    public IReadOnlyList<string> Handles(int count) =>
        Until(() => Enumerable.Range(0, count).Select(_ => Handle()).ToArray(),
            all => !all.Where((a, i) => all.Where((b, j) => i != j && b.Contains(a, StringComparison.Ordinal)).Any()).Any());

    //what a service asks for as its key
    public string Token() => string.Concat(Enumerable.Range(0, 32).Select(_ => TokenLetters[_random.Next(TokenLetters.Length)]));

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

    //FNV-1a over the name. string.GetHashCode changes with every process
    private static uint Fnv(string name)
    {
        var hash = 2_166_136_261u;
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash = unchecked((hash ^ b) * 16_777_619u);
        return hash;
    }
}
