namespace Gatto.Roles.Serve;

//the names of the servers a sentence speaks of, joined one way everywhere, and whether the sentence takes its plural
public static class HeldWords
{
    public static (string Text, bool Plural) Of(IReadOnlyList<string> ids) => ids.Count switch
    {
        0 => ("", false),
        1 => (ids[0], false),
        _ => (string.Join(", ", ids.Take(ids.Count - 1)) + " and " + ids[^1], true),
    };
}
