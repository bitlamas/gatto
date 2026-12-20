namespace Gatto.Core;

//a folder's entries in name order. Windows gives them so, and Linux gives them in whatever order the disk holds
internal static class Listing
{
    private static readonly EnumerationOptions AnyCase = new()
        { MatchCasing = MatchCasing.CaseInsensitive, MatchType = MatchType.Win32, AttributesToSkip = 0, IgnoreInaccessible = false };

    //the model files of one folder, in name order. MODEL.GGUF is one on every system
    public static string[] Gguf(string dir) => Sorted(Directory.GetFiles(dir, "*.gguf", AnyCase));

    //the letters of one folder, in no set order. LETTER.MD is one on every system
    public static string[] Letters(string dir) => Directory.GetFiles(dir, "*.md", AnyCase);

    public static string[] Sorted(string[] paths)
    {
        Array.Sort(paths, static (x, y) => string.Compare(x, y, StringComparison.OrdinalIgnoreCase) is var folded and not 0 ? folded : string.CompareOrdinal(x, y));
        return paths;
    }
}
