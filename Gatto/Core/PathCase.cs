namespace Gatto.Core;

//how this OS compares two folder names. a check that lets something through uses this one, since on Linux Proj is another folder than proj
internal static class PathCase
{
    private static bool Folds => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static StringComparison Comparison => Folds ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    //one spelling for a path that names a stored file
    public static string Key(string path) => Folds ? path.ToLowerInvariant() : path;

    public static StringComparer Comparer => Folds ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
