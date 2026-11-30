using System.Text.RegularExpressions;

namespace Gatto.Cli.Update;

//an ordered release version, so update tells a newer candidate from an older republished tag. a prerelease tail on a tag or a four-part version is not an update
internal readonly record struct ReleaseVersion(int Major, int Minor, int Patch)
{
    //keep [0-9] rather than \d, which in .NET matches every Unicode decimal digit. it is not the gate that rejects non-ASCII digits, so nothing pins it
    private static readonly Regex Shape =
        new(@"^[vV]?([0-9]+)\.([0-9]+)\.([0-9]+)$", RegexOptions.CultureInvariant);

    //never throws, a number that does not fit an int is unparseable rather than an exception
    public static bool TryParse(string? text, out ReleaseVersion v)
    {
        v = default;
        if (text is null) return false;

        var m = Shape.Match(text);
        if (!m.Success) return false;

        if (!int.TryParse(m.Groups[1].Value, out var major)
            || !int.TryParse(m.Groups[2].Value, out var minor)
            || !int.TryParse(m.Groups[3].Value, out var patch)) return false;

        v = new ReleaseVersion(major, minor, patch);
        return true;
    }

    //a build's own version and never a tag, so drop the dash and everything after it before the strict parse
    public static bool TryParseRunning(string? text, out ReleaseVersion v) => TryParseRunning(text, out v, out _);

    //the same parse, and whether a dash tail was dropped, since a prerelease sits below the release of its own number
    public static bool TryParseRunning(string? text, out ReleaseVersion v, out bool prerelease)
    {
        var dash = text?.IndexOf('-') ?? -1;
        prerelease = dash >= 0;
        return TryParse(prerelease ? text![..dash] : text, out v);
    }

    //whether this release replaces a build, which it does when newer or when the build is a prerelease of this number, so 0.5.7 replaces 0.5.7-rc
    public bool Replaces(ReleaseVersion build, bool prerelease) =>
        IsNewerThan(build) || (this == build && prerelease);

    //a tag with its leading v removed, since GattoVersion never has one. text only, and a string that is not a tag is returned as it came
    public static string Bare(string? tag) =>
        tag is { Length: > 1 } t && (t[0] == 'v' || t[0] == 'V') && char.IsDigit(t[1]) ? t[1..] : (tag ?? "");

    //the display form of a gatto version for update sentences: exactly one leading v however many it arrived with, and text that is no version comes back as it came
    public static string WithV(string? text)
    {
        if (text is not { Length: > 0 }) return text ?? "";
        var t = text;
        while (t.Length > 0 && (t[0] == 'v' || t[0] == 'V')) t = t[1..];
        return TryParseRunning(t, out _) ? "v" + t : text;
    }

    //component by component, and equal is not newer, the caller reads that as being on the latest
    public bool IsNewerThan(ReleaseVersion o) =>
        Major != o.Major ? Major > o.Major
        : Minor != o.Minor ? Minor > o.Minor
        : Patch > o.Patch;
}
