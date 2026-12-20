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
        //bash drops the quotes and the backslashes of a word, so ."."/x climbs and \env runs env
        var bare = Quoting().Replace(text, "");
        if (DotDot().IsMatch(text) || DotDot().IsMatch(bare) || BareCd().IsMatch(bare) || Environment().IsMatch(bare) || Indirect().IsMatch(text)) return true;

        var assigned = Assigned().Matches(text);
        foreach (Match m in Variable().Matches(text))
        {
            var name = m.Groups[1].Value;
            if (name is "HOME" or "OLDPWD" or "GATTO_HOME") return true;
            if (Harmless.Contains(name) || name.StartsWith("GATTO_", StringComparison.Ordinal)) continue;
            //an exported variable is written in capitals by custom, and one in small letters counts when gatto would hand it down
            var exported = name == name.ToUpperInvariant() ? name.Any(char.IsLetter) : System.Environment.GetEnvironmentVariable(name) is not null;
            if (exported && !assigned.Any(a => Sets(a, name) && text.AsSpan(a.Index + a.Length, Math.Max(0, m.Index - a.Index - a.Length)).IndexOfAny(";\n&|") >= 0)) return true;
        }

        text = Blanked(text);
        if (Tilde().IsMatch(text)) return true;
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

    //the shell's own variables and awk's, which hold nothing of the user's
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
        { "PWD", "RANDOM", "LINENO", "SECONDS", "PIPESTATUS", "REPLY", "OPTARG", "OPTIND", "BASH_REMATCH", "UID", "NF", "NR", "FNR" };

    //an earlier statement gave the name its value. the same statement doesn't count, since bash reads the variable before it sets it
    private static bool Sets(Match assignment, string name) => assignment.Groups[1].Value == name || assignment.Groups[2].Value == name;

    //the text with the slashes and tildes of a tool's pattern or separator written over, so only what can open a file is left to judge
    private static string Blanked(string text)
    {
        var chars = text.ToCharArray();
        foreach (var shape in new[] { Awk(), Sed(), Grep(), Separator() })
            foreach (Match m in shape.Matches(text))
                foreach (Capture c in m.Groups["p"].Captures)
                    for (var i = c.Index; i < c.Index + c.Length; i++)
                        if (chars[i] is '/' or '~') chars[i] = 'x';
        return new string(chars);
    }

    //what follows each mention of gatto's own folder in the text, empty when the folder itself is named. case is ignored, since this one only ever asks
    public static List<string> HomeMentions(string command, IEnumerable<string> homes, string profile)
    {
        //quotes and backslashes change nothing about the path bash opens, and neither does a doubled slash or a dot segment
        var text = Same().Replace(Quoting().Replace(command, ""), "/");
        var names = new List<string> { @"\$(?:GATTO_HOME\b|\{GATTO_HOME\b[^}\s]*\})" };
        foreach (var home in homes.Select(h => h.TrimEnd('/')).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal))
        {
            names.Add(Regex.Escape(home));
            var tail = profile.Length == 0 ? "." : Path.GetRelativePath(profile, home);
            if (tail != "." && !tail.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(tail))
                names.Add(@"(?:~[\w.\-]*|\$(?:HOME|\{HOME\b[^}\s]*\}))/" + Regex.Escape(tail));
        }
        return Regex.Matches(text, "(?:" + string.Join('|', names) + @")(?<rest>/[^\s;|&<>(){},:]*|(?![\w.\-]))", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["rest"].Value.Trim('/')).ToList();
    }

    public static bool Climbs(string command) => DotDot().IsMatch(Quoting().Replace(command, ""));

    [GeneratedRegex(@"[""'\\]")]
    private static partial Regex Quoting();

    [GeneratedRegex(@"/(?:\.?/)+")]
    private static partial Regex Same();

    //two dots as a whole segment, after the letters of a short flag too
    [GeneratedRegex(@"(?:^|[\s""'=({,:;|&<>`/\\@]|(?<=(?:^|\s)-[A-Za-z]+))\.\.(?:$|[\s""'`/;|&<>(){},:])")]
    private static partial Regex DotDot();

    //a tilde where a path can start, a user's name after it or not. as a word of its own, =~ compares
    [GeneratedRegex(@"(?:^|[\s""'({,:;|&<>`]|(?<!\s)=|=(?=~\S))~")]
    private static partial Regex Tilde();

    //where bash reads a command's name, past the words and assignments that can come before it. an escaped separator is an argument
    private const string Start = @"(?:^|(?<!\\)[\n;|&()`]|(?<!\$)\{)\s*(?:(?:then|do|else|elif|if|while|until|!|command|builtin|exec|time|sudo|nohup|[A-Za-z_]\w*=[^\s;|&]*)\s+)*";

    //a command with no argument left, a redirect or a comment aside
    private const string Bare = @"[ \t]*(?:$|[;|&)}`\r\n<>#]|\d[<>])";

    //cd with no folder goes home, and cd - goes back to somewhere the text doesn't say
    [GeneratedRegex(Start + @"cd(?:[ \t]+-[A-Za-z\-]*)*" + Bare)]
    private static partial Regex BareCd();

    //the commands that print the whole environment, and awk's name for it
    [GeneratedRegex(Start + @"(?:(?:printenv|env|compgen)(?:$|[\s;|&)}`<>])|(?:export|declare|typeset)[ \t]+-[A-Za-z]*p|(?:export|set|declare|typeset)(?:[ \t]+-x)?" + Bare + @")|\bENVIRON\b")]
    private static partial Regex Environment();

    //a variable read by a name that another one holds. the keys of an array are its own
    [GeneratedRegex(@"\$\{!(?!\w+\[[@*]\]\})")]
    private static partial Regex Indirect();

    //an awk script in single quotes and the separator before it. awk names a file only by a string in double quotes, so a script with a slash inside one is left to judge
    [GeneratedRegex(Start + @"[gmn]?awk(?:\s+-F\s*(?<p>'[^']*'|""[^""$`]*""|[^\s'""$`<>;|&()]+)|\s+-v\s+\w+=(?:'[^']*'|""[^""]*""|[^\s'""]+))*\s+(?<p>'(?:[^'""]|""[^""'/~]*"")*')")]
    private static partial Regex Awk();

    //the lines a sed script starts by choosing, /a/ or /a/,/b/. what follows can name a file and is left to judge
    [GeneratedRegex(Start + @"sed(?:\s+-(?:[nErsuz]+|i[\w.]*))*(?:\s+-[nErsuz]*e)?\s+['""](?<p>/(?:[^/\\\n'""$`]|\\.|\$(?![({\w]))*/(?:,/(?:[^/\\\n'""$`]|\\.|\$(?![({\w]))*/)?)")]
    private static partial Regex Sed();

    //the quoted pattern of a grep, its first argument after flags that take no file
    [GeneratedRegex(Start + @"(?:[ef]?grep|rg)(?:\s+-(?:[nrRiwvclLhHoEFPzsqaIxu]+|[ABCm]\s*\d+|-color(?:=\w+)?|-(?:include|exclude|exclude-dir)=(?:'[^']*'|""[^""$`]*""|[^\s'""$`<>;|&()]+)))*(?:\s+-[nrRiwvclLhHoEFPzsqaIxu]*e)?\s+(?<p>'[^'\n]*'|""(?:[^""\\\n$`]|\\.)*"")")]
    private static partial Regex Grep();

    //a slash that tr, cut or the shell splits and replaces on, and one between two numbers
    [GeneratedRegex("(?:" + Start + @"(?:tr\s(?<p>[^;|&\n<>`$()]*)|cut\b[^;|&\n<>`$()'""]*?\s-d\s*['""]?(?<p>/)['""]?(?=$|[\s;|&)])|(?:expr|echo)\s+\d+\s+(?<p>/)\s+\d))|(?:^|[\s;(])IFS=['""]?(?<p>/)['""]?(?=[\s;])|\$\{\w+//?(?<p>\\/)/[^/}]*\}")]
    private static partial Regex Separator();

    [GeneratedRegex(@"\$(?:\{[!#]?)?([A-Za-z_]\w*)")]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?:^|[\s;|&({`])([A-Za-z_]\w*)\+?=|(?<=\b(?:for|select)\s+|\b(?:read|mapfile|readarray)\s+(?:-\w+\s+)*(?:\w+\s+)*)([A-Za-z_]\w*)")]
    private static partial Regex Assigned();

    //a slash where a path can start, after the letters of a short flag and curl's @ too, as in -I/usr/include
    [GeneratedRegex(@"(?:(?<=^|[\s""'=({,:;|&<>`\\@])|(?<=(?:^|\s)-[A-Za-z]+))/")]
    private static partial Regex Rooted();

    //arithmetic opens no file, and its slash divides
    [GeneratedRegex(@"\$?\(\([^()]*\)\)")]
    private static partial Regex Arithmetic();

    //file: names a folder, so it is no URL here, and an & with no key after it ends the command
    [GeneratedRegex(@"(?<![\w+.\-])(?!file:)[a-z][a-z0-9+.\-]+://(?:[^\s""'<>|;)`$&]|&(?=[\w.%\-]*=))*", RegexOptions.IgnoreCase)]
    private static partial Regex Url();
}
