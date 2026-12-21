namespace Gatto.Core;

//a passing note for the banner's right edge, with a shorter wording for a window too narrow for the first
public sealed record Aside(string Text, string Short)
{
    //a third wording for a window too narrow for Short, absent when two are enough
    public string? Least { get; init; }

    //drawn in the warning colour rather than dim, for a note the user acts on
    public bool Warn { get; init; }

    //the words that end Text and are drawn dim even in a warning, which the shorter wordings leave out
    public string Tail { get; init; } = "";

    //a note that must be seen takes a row of its own under the item when no wording fits
    public bool Keep { get; init; }
}
