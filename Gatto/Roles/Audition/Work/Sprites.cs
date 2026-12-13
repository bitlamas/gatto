namespace Gatto.Roles.Audition.Work;

//the cats a page shows, drawn and faded beforehand and held in the program. nothing is drawn while it runs
internal static class Sprites
{
    //lies on the top edge of a box, its tail over the corner
    public static string Perch { get; } = Address("perch");

    //the same with a hat on, for the list of runs
    public static string PerchHat { get; } = Address("perch-hat");

    //walks along a line
    public static string Walk { get; } = Address("walk");

    //one for each turn by its place in the run, so a cat never says how a turn went
    private static readonly string[] Turns = [.. new[] { "laptop", "desk", "hat", "keyboard", "wave" }.Select(Address)];

    public static string OfTurn(int at) => Turns[at % Turns.Length];

    internal static byte[] Bytes(string name)
    {
        using var stream = typeof(Sprites).Assembly.GetManifestResourceStream($"Gatto.Roles.Audition.Work.Art.{name}.png")
            ?? throw new InvalidOperationException($"the picture {name} is not in this build");
        using var all = new MemoryStream();
        stream.CopyTo(all);
        return all.ToArray();
    }

    private static string Address(string name) => "data:image/png;base64," + Convert.ToBase64String(Bytes(name));
}
