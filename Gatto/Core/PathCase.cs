namespace Gatto.Core;

//how this OS compares two folder names. a check that lets something through uses this one, since on Linux Proj is another folder than proj
internal static class PathCase
{
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
