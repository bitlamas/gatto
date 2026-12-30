using System.Text;
using System.Text.RegularExpressions;

namespace Gatto.Core.Loop.Permissions;

//the reading of a bash command's text, the twin of WorkspaceBoundary's PowerShell one. a screen and not a wall, so what it can't judge counts as reaching out
internal static partial class PosixCommandText
{
    private const string Enders = " \t\r\n\"'`;|&<>(){},:";

    //what in the text reaches outside, null when nothing does. root is the working folder with its separator, inside judges one full path
    public static string? Reach(string command, string root, Func<string, bool> inside) =>
        Spellings(command).Select(c => Cause(c, root, inside)).FirstOrDefault(c => c is not null);

    private static string? Cause(string command, string root, Func<string, bool> inside)
    {
        //http: can be a folder's name too, so an address that climbs out when read as a path stays in the text
        var text = Url().Replace(command, m => Path.GetFullPath(Path.Combine(root, m.Value.Replace("\\", "").Replace("\0", ""))).StartsWith(root, StringComparison.Ordinal) ? " " : m.Value);
        //the text before the comma below goes in, so a cause that quotes an operator quotes the one that was written
        var written = Quoting().Replace(text, "");
        //a path can start after the operator of ${x:-...}, so it is read as the comma after which a path is looked for. an address right after it stays in the text, since one after a + can stand before a path of its own
        text = Operator().Replace(text, ",");
        //only the slash is taken out, since bash still runs and expands what stands inside arithmetic
        text = Arithmetic().Replace(text, m => m.Value.Replace('/', ' '));
        //bash drops the quotes and the backslashes of a word, so ."."/x climbs and \env runs env
        var bare = Quoting().Replace(text, "");
        if (DotDot().Match(bare) is { Success: true } up) return Climbing(bare, up);
        if (DotDot().Match(text) is { Success: true } quoted) return Climbing(text, quoted);
        if (BareCd().IsMatch(bare)) return "it runs cd with no folder";
        if (Environment().IsMatch(bare)) return "it reads the whole environment";
        if (Indirect().Match(written) is { Success: true } named) return "it reads " + WorkspaceBoundary.Word(written, named.Index, " \t\r\n\"'`;|&<>()");
        if (PwdBent().Match(written) is { Success: true } bent) return "it names " + WorkspaceBoundary.Word(written, bent.Index, " \t\r\n\"'`;|&<>()=");

        var assigned = Assigned().Matches(text);
        foreach (Match m in Variable().Matches(text))
        {
            var name = m.Groups[1].Value;
            if (name is "HOME" or "OLDPWD" or "GATTO_HOME") return "it reads $" + name;
            if (Harmless.Contains(name) || (SystemSet.Contains(name) && Plain(text, m)) || name.StartsWith("GATTO_", StringComparison.Ordinal)) continue;
            //an exported variable is written in capitals by custom, and one in small letters counts when gatto would hand it down
            var exported = name == name.ToUpperInvariant() ? name.Any(char.IsLetter) : System.Environment.GetEnvironmentVariable(name) is not null;
            if (exported && !assigned.Any(a => Sets(a, name) && text.AsSpan(a.Index + a.Length, Math.Max(0, m.Index - a.Index - a.Length)).IndexOfAny(";\n&|") >= 0)) return "it reads $" + WorkspaceBoundary.Cut(name);
        }

        text = Blanked(text);
        if (Tilde().Match(text) is { Success: true } tilde) return "it names " + WorkspaceBoundary.Word(text, tilde.Index + tilde.Length - 1, Enders + "=");
        foreach (Match m in Rooted().Matches(text))
        {
            var rest = text[m.Index..];
            //the working folder spelled in full passes even with a space in it
            if (rest.StartsWith(root[..^1], StringComparison.Ordinal)
                && (rest.Length == root.Length - 1 || rest[root.Length - 1] == '/' || Enders.Contains(rest[root.Length - 1]))) continue;
            var end = rest.IndexOfAny(Enders.ToCharArray());
            var path = end < 0 ? rest : rest[..end];
            if (path is "/dev/null" or "/dev/stdin" or "/dev/stdout" or "/dev/stderr") continue;
            if (!inside(path)) return "it names " + WorkspaceBoundary.Cut(path);
        }
        return null;
    }

    private static string Climbing(string text, Match m) => "it names " + WorkspaceBoundary.Word(text, m.Index + m.Value.IndexOf("..", StringComparison.Ordinal), Enders + "=");

    //the name alone, in braces or not. an operator in the braces can put a path in its place
    private static bool Plain(string text, Match m) => m.Value[1] != '{' || (m.Value.Length == m.Groups[1].Length + 2 && m.Index + m.Length < text.Length && text[m.Index + m.Length] == '}');

    //bash joins a word split by a backslash at the end of a line, but not in a comment, so the text is judged both ways. the joined one goes first, since its causes are whole words
    private static IEnumerable<string> Spellings(string command) =>
        command.Contains("\\\n", StringComparison.Ordinal) ? Decoded(command.Replace("\\\n", "", StringComparison.Ordinal)).Concat(Decoded(command)) : Decoded(command);

    //the text as written, and as bash reads it when a $'...' can hold escapes, where \x2f is a slash
    private static IEnumerable<string> Decoded(string command)
    {
        yield return command;
        if (!DollarQuote().IsMatch(command)) yield break;
        //the end of 'x$' only looks like an opening, so every place that could be one is read. the text as written is judged too, so nothing gets past by it
        var within = new bool[command.Length];
        foreach (Match m in EscapedBody().Matches(command)) Array.Fill(within, true, m.Groups["b"].Index, m.Groups["b"].Length);
        var read = DollarQuote().Replace(Escape().Replace(command, m => within[m.Index] ? Unescaped(m) : m.Value), "");
        //a zero ends the quoted text for bash, whatever follows it
        yield return AfterZero().Replace(read, "");
    }

    private static string Unescaped(Match m)
    {
        if (m.Groups["hex"] is { Success: true } hex) return Char(Convert.ToUInt32(hex.Value[Math.Max(0, hex.Length - 2)..], 16));
        if (m.Groups["code"] is { Success: true } code) return Char(Convert.ToUInt32(code.Value, 16));
        if (m.Groups["octal"] is { Success: true } octal) return Char(Convert.ToUInt32(octal.Value, 8) & 0xff);
        if (m.Groups["control"] is { Success: true } control) return Char(control.Value[0] & 0x1fu);
        return m.Value[1] switch { 'n' or 'r' or 'f' or 'v' => "\n", 't' => "\t", 'a' or 'b' or 'e' or 'E' => "\u0001", '\'' or '"' or '\\' or '?' => m.Value[1..], _ => m.Value };
    }

    private static string Char(uint code) => Rune.IsValid(code) ? new Rune(code).ToString() : "?";

    //the shell's own variables and awk's, which hold nothing of the user's
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
        { "PWD", "RANDOM", "LINENO", "SECONDS", "PIPESTATUS", "REPLY", "OPTARG", "OPTIND", "BASH_REMATCH", "UID", "NF", "NR", "FNR" };

    //what the system sets to a name or a number. one can be unset, as any name can, and what a command computes is not read here
    private static readonly HashSet<string> SystemSet = new(StringComparer.Ordinal) { "USER", "LOGNAME", "HOSTNAME", "EUID", "PPID", "SHLVL" };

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
        var texts = Spellings(command).Select(c => Same().Replace(Quoting().Replace(c, ""), "/"));
        var names = new List<string> { @"\$(?:GATTO_HOME\b|\{GATTO_HOME\b[^}\s]*\})" };
        foreach (var home in homes.Select(h => h.TrimEnd('/')).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal))
        {
            names.Add(Regex.Escape(home));
            var tail = profile.Length == 0 ? "." : Path.GetRelativePath(profile, home);
            if (tail != "." && !tail.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(tail))
                names.Add(@"(?:~[\w.\-]*|\$(?:HOME|\{HOME\b[^}\s]*\}))/" + Regex.Escape(tail));
        }
        return texts.SelectMany(text => Regex.Matches(text, "(?:" + string.Join('|', names) + @")(?<rest>/[^\s;|&<>(){},:]*|(?![\w.\-]))", RegexOptions.IgnoreCase))
            .Select(m => m.Groups["rest"].Value.Trim('/')).ToList();
    }

    public static bool Climbs(string command) => Spellings(command).Any(c => DotDot().IsMatch(Quoting().Replace(c, "")));

    //the dollar of $'...' and of $"...", which goes with the quotes
    [GeneratedRegex(@"\$(?=['""])")]
    private static partial Regex DollarQuote();

    [GeneratedRegex(@"(?<=\$')(?=(?<b>(?:[^'\\]|\\.)*))", RegexOptions.Singleline)]
    private static partial Regex EscapedBody();

    [GeneratedRegex(@"\\(?:x(?:\{(?<hex>[0-9A-Fa-f]+)\}?|(?<hex>[0-9A-Fa-f]{1,2}))|u(?<code>[0-9A-Fa-f]{1,4})|U(?<code>[0-9A-Fa-f]{1,8})|(?<octal>[0-7]{1,3})|c(?<control>.)|.)", RegexOptions.Singleline)]
    private static partial Regex Escape();

    [GeneratedRegex(@"\0[^']*")]
    private static partial Regex AfterZero();

    [GeneratedRegex(@"[""'\\]")]
    private static partial Regex Quoting();

    [GeneratedRegex(@"/(?:\.?/)+")]
    private static partial Regex Same();

    //two dots as a whole segment, after the letters of a short flag too, which can stand after an operator in braces
    [GeneratedRegex(@"(?:^|[\s""'=({,:;|&<>`/\\@]|(?<=(?:^|\s|\$\{[^\s}]*[,=])-[A-Za-z]+))\.\.(?:$|[\s""'`/;|&<>(){},:])")]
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

    //the last character of the operator in ${x:-...}, ${x-...} and the two with a plus, for an element of an array and a numbered argument too. the index of an element can hold one more in it. the = of the other two needs no help
    [GeneratedRegex(@"(?<=\$\{(?:\w+|[@*#?$!\-])(?:\[(?:[^\[\]]|\[[^\[\]]*\])*\])?:?)[-+]")]
    private static partial Regex Operator();

    [GeneratedRegex(@"\$(?:\{[!#]?)?([A-Za-z_]\w*)")]
    private static partial Regex Variable();

    //the working folder's variable is that folder only when whole. an operator on it, or a name joined to it, is another folder, and its last name alone is no path
    [GeneratedRegex(@"\$(?:PWD|\{PWD\})(?=[.\-+@~]*\w)|\$\{PWD(?!\}|##\*/\})")]
    private static partial Regex PwdBent();

    [GeneratedRegex(@"(?:^|[\s;|&({`])([A-Za-z_]\w*)\+?=|(?<=\b(?:for|select)\s+|\b(?:read|mapfile|readarray)\s+(?:-\w+\s+)*(?:\w+\s+)*)([A-Za-z_]\w*)")]
    private static partial Regex Assigned();

    //a slash where a path can start, after the letters of a short flag and curl's @ too, as in -I/usr/include
    [GeneratedRegex(@"(?:(?<=^|[\s""'=({,:;|&<>`\\@])|(?<=(?:^|\s|\$\{[^\s}]*[,=])-[A-Za-z]+))/")]
    private static partial Regex Rooted();

    //arithmetic opens no file, and its slash divides. after < or > the same brackets run a command, and around quoted text they are another language's
    [GeneratedRegex(@"\$\(\([^()`]*\)\)|(?<![^\s;|&(])\(\([^()`""']*\)\)")]
    private static partial Regex Arithmetic();

    //an address on the network. any other scheme may name a file, and an & with no key after it ends the command, as a comma ends an item in braces
    [GeneratedRegex(@"(?<![\w+.\-])(?:(?:[a-z]+\+)?(?:https?|ssh)|wss?|s?ftps?|git|svn|rsync|tcp|udp|s3|gs|redis|amqp|mongodb|mysql|postgres(?:ql)?)://(?:[^\s""'<>|;)`$&,{}]|&(?=[\w.%\-]*=))*", RegexOptions.IgnoreCase)]
    private static partial Regex Url();
}
