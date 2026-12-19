namespace Gatto.Core;

//how this OS compares two folder names. a check that lets something through uses this one, since on Linux Proj is another folder than proj
internal static class PathCase
{
    private static bool Folds => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static StringComparison Comparison => Folds ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer Comparer => Folds ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
