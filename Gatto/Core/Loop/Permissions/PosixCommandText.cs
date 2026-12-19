using System.Text.RegularExpressions;

namespace Gatto.Core.Loop.Permissions;

//the reading of a bash command's text, the twin of WorkspaceBoundary's PowerShell one. a screen and not a wall, so what it can't judge counts as reaching out
internal static partial class PosixCommandText
{
    private const string Enders = " \t\r\n\"'`;|&<>(){},:";

    //true when the text reaches outside. root is the working folder with its separator, inside judges one full path
    public static bool Leaves(string command, string root, Func<string, bool> inside)
    {
        var text = Arithmetic().Replace(Url().Replace(command, " "), " ");
        if (DotDot().IsMatch(text) || Tilde().IsMatch(text) || BareCd().IsMatch(text) || Environment().IsMatch(text)) return true;

        var assigned = Assigned().Matches(text).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToHashSet(StringComparer.Ordinal);
        foreach (Match m in Variable().Matches(text))
        {
            var name = m.Groups[1].Value;
            if (name is "HOME" or "OLDPWD" or "GATTO_HOME") return true;
            //an exported variable is written in capitals by custom. the command's own, the working folder and gatto's session facts stay
            if (name == name.ToUpperInvariant() && name.Any(char.IsLetter) && name != "PWD"
                && !name.StartsWith("GATTO_", StringComparison.Ordinal) && !assigned.Contains(name)) return true;
        }

        foreach (Match m in Rooted().Matches(text))
        {
            var rest = text[m.Index..];
            //the working folder spelled in full passes even with a space in it
            if (rest.StartsWith(root[..^1], StringComparison.Ordinal)
                && (rest.Length == root.Length - 1 || rest[root.Length - 1] == '/' || Enders.Contains(rest[root.Length - 1]))) continue;
            var end = rest.IndexOfAny(Enders.ToCharArray());
            var path = end < 0 ? rest : rest[..end];
            if (path is "/dev/null" or "/dev/stdin" or "/dev/stdout" or "/dev/stderr") continue;
            if (!inside(path)) return true;
        }
        return false;
    }

    //what follows each mention of gatto's own folder in the text, empty when the folder itself is named. case is ignored, since this one only ever asks
    public static List<string> HomeMentions(string command, IEnumerable<string> homes, string profile)
    {
        //quotes and backslashes change nothing about the path bash opens, and neither does a doubled slash or a dot segment
        var text = Same().Replace(Quoting().Replace(command, ""), "/");
        var names = new List<string> { @"\$(?:GATTO_HOME\b|\{GATTO_HOME\})" };
        foreach (var home in homes.Select(h => h.TrimEnd('/')).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal))
        {
            names.Add(Regex.Escape(home));
            var tail = profile.Length == 0 ? "." : Path.GetRelativePath(profile, home);
            if (tail != "." && !tail.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(tail))
                names.Add(@"(?:~[\w.\-]*|\$(?:HOME|\{HOME\}))/" + Regex.Escape(tail));
        }
        return Regex.Matches(text, "(?:" + string.Join('|', names) + @")(?<rest>/[^\s;|&<>(){},:]*|(?![\w.\-]))", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["rest"].Value.Trim('/')).ToList();
    }

    public static bool Climbs(string command) => DotDot().IsMatch(Quoting().Replace(command, ""));

    [GeneratedRegex(@"[""'\\]")]
    private static partial Regex Quoting();

    [GeneratedRegex(@"/(?:\.?/)+")]
    private static partial Regex Same();

    //two dots as a whole segment
    [GeneratedRegex(@"(?:^|[\s""'=({,:;|&<>`/\\])\.\.(?:$|[\s""'`/;|&<>(){},:])")]
    private static partial Regex DotDot();

    //a tilde where a path can start, a user's name after it or not
    [GeneratedRegex(@"(?:^|[\s""'=({,:;|&<>`])~")]
    private static partial Regex Tilde();

    //cd with no folder goes home, and cd - goes back to somewhere the text doesn't say
    [GeneratedRegex(@"(?:^|[\n;|&({`])\s*cd(?:[ \t]+--?)?[ \t]*(?:$|[;|&)}`\r\n])")]
    private static partial Regex BareCd();

    //the commands that print the whole environment
    [GeneratedRegex(@"(?:^|[\n;|&({`])\s*(?:printenv|env|export\s+-p|declare\s+-[px]+|compgen)(?:$|[\s;|&)}`])")]
    private static partial Regex Environment();

    [GeneratedRegex(@"\$(?:\{[!#]?)?([A-Za-z_]\w*)")]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?:^|[\s;|&({`])([A-Za-z_]\w*)\+?=|(?<=\b(?:for|read)\s+)([A-Za-z_]\w*)")]
    private static partial Regex Assigned();

    //a slash where a path can start, after the letter of a short flag too, as in -I/usr/include
    [GeneratedRegex(@"(?:(?<=^|[\s""'=({,:;|&<>`\\])|(?<=(?:^|\s)-[A-Za-z]))/")]
    private static partial Regex Rooted();

    //arithmetic opens no file, and its slash divides
    [GeneratedRegex(@"\$?\(\([^()]*\)\)")]
    private static partial Regex Arithmetic();

    //file: names a folder, so it is no URL here
    [GeneratedRegex(@"(?<![\w+.\-])(?!file:)[a-z][a-z0-9+.\-]+://[^\s""'<>|;)`$]*", RegexOptions.IgnoreCase)]
    private static partial Regex Url();
}
