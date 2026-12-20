using System.Runtime.InteropServices;

namespace Gatto.Terminal;

//the time of day in the user's own Windows short-time format. invariant globalization hides that format from .NET, so Windows formats the time itself
public static class LocalClock
{
    private const uint LocaleShortTime = 0x79;
    private const int BufferChars = 80;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetLocaleInfoEx(string? localeName, uint type, char[] data, int chars);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetTimeFormatEx(string? localeName, uint flags, ref SystemTime time, string? format, char[] output, int chars);

    //null when Windows cannot answer, so the turn line leaves the time out and never guesses a format
    public static string? Now() =>
        OperatingSystem.IsLinux() ? LinuxFormat(DateTime.Now, LinuxTimePattern()) : Format(DateTime.Now, ShortTimePattern(null), null);

    private const int LcTimeMask = 1 << 2;   //the category is 2 in glibc and in musl
    private const int TimeFormatItem = 0x2002A;   //the T_FMT item, the same number in both

    [DllImport("libc")] private static extern nint newlocale(int mask, [MarshalAs(UnmanagedType.LPStr)] string name, nint from);
    [DllImport("libc")] private static extern nint nl_langinfo_l(int item, nint locale);
    [DllImport("libc")] private static extern void freelocale(nint locale);

    //the user's own LC_TIME, read through a locale of its own so the process keeps the one it has
    private static string? LinuxTimePattern()
    {
        try
        {
            var locale = newlocale(LcTimeMask, "", 0);
            if (locale == 0) return null;
            try { return Marshal.PtrToStringUTF8(nl_langinfo_l(TimeFormatItem, locale)); }
            finally { freelocale(locale); }
        }
        catch (Exception) { return null; }
    }

    //only the clock is taken from the pattern, 12 hours when it names one. a locale that is not installed reads as 24 hours
    internal static string LinuxFormat(DateTime local, string? pattern) =>
        local.ToString(pattern is not null && (pattern.Contains("%r") || pattern.Contains("%I") || pattern.Contains("%l") || pattern.Contains("%p")) ? "h:mm tt" : "HH:mm",
            System.Globalization.CultureInfo.InvariantCulture);

    //a null locale name means the user's own setting, and an empty one is the invariant locale that always reads HH:mm
    public static string? ShortTimePattern(string? localeName)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var buffer = new char[BufferChars];
            var n = GetLocaleInfoEx(localeName, LocaleShortTime, buffer, buffer.Length);
            return n > 1 ? new string(buffer, 0, n - 1) : null;
        }
        catch (Exception) { return null; }
    }

    //the text goes into one committed terminal row, so a control character in a hand-edited pattern drops the time rather than break the row
    public static string? Format(DateTime local, string? pattern, string? localeName)
    {
        if (pattern is null || !OperatingSystem.IsWindows()) return null;
        try
        {
            var time = new SystemTime
            {
                Year = (ushort)local.Year, Month = (ushort)local.Month, DayOfWeek = (ushort)local.DayOfWeek, Day = (ushort)local.Day,
                Hour = (ushort)local.Hour, Minute = (ushort)local.Minute, Second = (ushort)local.Second, Milliseconds = (ushort)local.Millisecond,
            };
            var buffer = new char[BufferChars];
            var n = GetTimeFormatEx(localeName, 0, ref time, pattern, buffer, buffer.Length);
            if (n <= 1) return null;
            var text = new string(buffer, 0, n - 1).Trim();
            return text.Length == 0 || text.Any(char.IsControl) ? null : text;
        }
        catch (Exception) { return null; }
    }
}
