using System.Text.RegularExpressions;

namespace Gatto.Core.Loop.Permissions;

//where a tool may reach: a file tool by its resolved path, a shell command only by its text, so the shell half is a screen and not a wall
internal sealed partial class WorkspaceBoundary(string workingFolder, Func<string, bool> granted, string? home, string? profile = null, Func<string, string?>? finalOf = null)
{
    private readonly Func<string, string?> _finalOf = finalOf ?? FinalPath.OnDisk;
    private readonly string _root = Terminate(Path.GetFullPath(workingFolder));
    private readonly string? _home = home is { Length: > 0 } h ? Terminate(Path.GetFullPath(h)) : null;

    //the same two folders where they land on disk, the text standing in when the disk gives no answer. the screens of a command keep the text
    private readonly string _rootFinal = FinalOr(finalOf ?? FinalPath.OnDisk, workingFolder);
    private readonly string? _homeFinal = home is { Length: > 0 } hf ? FinalOr(finalOf ?? FinalPath.OnDisk, hf) : null;

    //this home as a shell spells it from the user's folder, ~\.gatto by default and ~\.gatto-b for a second home, null when the home sits elsewhere
    private readonly Regex? _homeFromProfile = FromProfile(home, profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    //under the working folder or a folder the project granted where the path lands on disk, whole segments so a sibling with a longer name is outside. no answer is outside
    public bool Inside(string fullPath) => _finalOf(fullPath) is { } final && (Under(final, _rootFinal, PathCase.Comparison) || granted(final));

    //under gatto's own folder by its text or where it lands on disk, which no tool writes
    public bool InHome(string fullPath) =>
        _home is not null && (Under(fullPath, _home) || (_finalOf(fullPath) is { } final && Under(final, _homeFinal!)));

    //under one of the named places of gatto's own folder where the path lands on disk, so a link inside one reaches no further than it
    public bool InHomePlace(string fullPath, IReadOnlyList<string> places) =>
        _homeFinal is not null && _finalOf(fullPath) is { } final && places.Any(p => Under(final, Terminate(Path.Combine(_homeFinal, p)), PathCase.Comparison));

    //the other harness's skills in the user's folder, which gatto reads under compat and a tool writes only on a yes
    private readonly string _claudeSkills = Terminate(Path.Combine(profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills"));
    private readonly string _claudeSkillsFinal = FinalOr(finalOf ?? FinalPath.OnDisk,
        Path.Combine(profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills"));

    //under the other harness's skills folder by its text or where it lands on disk
    public bool InClaudeSkills(string fullPath) =>
        Under(fullPath, _claudeSkills) || (_finalOf(fullPath) is { } final && Under(final, _claudeSkillsFinal));

    //the held skills' folders where they land, resolved once for each list the session hands in. a folder that is itself a link gets no exception
    private HeldFolders? _skillFolders;

    private sealed record HeldFolders(IReadOnlyList<Gatto.Core.Skills.Skill> Held, List<string> Finals);

    //under the folder of a held skill where the path lands on disk, whole segments, so a sibling whose name extends the skill's is outside
    public bool InSkill(string fullPath, IReadOnlyList<Gatto.Core.Skills.Skill> held)
    {
        if (held.Count == 0 || _finalOf(fullPath) is not { } final) return false;
        var cached = _skillFolders;
        if (cached is null || !ReferenceEquals(cached.Held, held))
            _skillFolders = cached = new HeldFolders(held,
                held.Where(s => !s.FolderIsLink).Select(s => _finalOf(s.Folder)).OfType<string>().Select(f => Terminate(Path.GetFullPath(f))).ToList());
        return cached.Finals.Any(folder => Under(final, folder, PathCase.Comparison));
    }

    private static string FinalOr(Func<string, string?> finalOf, string folder) =>
        Terminate(finalOf(Path.GetFullPath(folder)) is { } final ? Path.GetFullPath(final) : Path.GetFullPath(folder));

    //case is ignored where a yes only asks the user, and a check that lets a path through hands in the disk's own rule
    private static bool Under(string fullPath, string root, StringComparison rule = StringComparison.OrdinalIgnoreCase) =>
        Terminate(Path.GetFullPath(fullPath)).StartsWith(root, rule);

    //what a bash command says after each mention of the home, by its text or by where it lands on disk
    private List<string> HomeMentions(string command) => PosixCommandText.HomeMentions(command, [_home!, _homeFinal!], _profile);
    private readonly string _profile = profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    //true when the command's text reaches for something outside the working folder or a grant. a path built at run time from parts is not seen here
    public bool Leaves(string command) => Reach(command) is not null;

    //the first thing in the command's text that reaches outside, as the refusal says it, null when nothing does
    public string? Reach(string command)
    {
        if (!OperatingSystem.IsWindows()) return PosixCommandText.Reach(command, _root, StartsWithRoot);
        //a URL is a network address and no folder, so the path patterns skip it whole and the variable screen reads it without its percent escapes
        var text = Url().Replace(Blanked(command), " ").Replace('/', '\\');
        var reads = Url().Replace(command, m => PercentEscape().Replace(m.Value, ""));
        if (Upward().Match(text) is { Success: true } up)
            return "it names " + Word(text, up.Index + up.Value.IndexOf(up.Value.Contains("..", StringComparison.Ordinal) ? '.' : '\\'), Enders);
        //gatto's own variables and the names the system sets are read out of the text first, so the pattern judges whatever the command reads besides them
        reads = SystemReads().Replace(GattoReads().Replace(reads, " "), " ");
        if (Elsewhere().Match(reads) is { Success: true } read)
            return read.Value.IndexOf('~') is >= 0 and var tilde ? "it names " + Word(reads, read.Index + tilde, Enders) : "it reads " + Cut(read.Value);

        foreach (Match m in Rooted().Matches(text))
        {
            var rest = text[m.Index..];
            //the working folder spelled in full passes even with a space in it, a grant is read up to the first space or quote
            if (rest.StartsWith(_root[..^1], StringComparison.OrdinalIgnoreCase)
                && (rest.Length == _root.Length - 1 || rest[_root.Length - 1] == '\\' || PathEnders.Contains(rest[_root.Length - 1]))) continue;
            var end = rest.IndexOfAny(PathEnders.ToCharArray());
            var path = end < 0 ? rest : rest[..end];
            if (!StartsWithRoot(path)) return "it names " + Cut(path);
        }
        return null;
    }

    private const string PathEnders = " \t\r\n\"';|),";
    private const string Enders = PathEnders + "(=";

    //the word of the text around one place in it
    internal static string Word(string text, int at, string enders)
    {
        var start = at == 0 ? 0 : text.LastIndexOfAny(enders.ToCharArray(), at - 1) + 1;
        var end = text.IndexOfAny(enders.ToCharArray(), at);
        return Cut(end < 0 ? text[start..] : text[start..end]);
    }

    //a word can be as long as the command, and a refusal needs only enough of it to be found. a control character it spells out would act on the terminal
    internal static string Cut(string word) =>
        string.Concat((word.Length <= 200 ? word : word[..Gatto.Core.Tools.ToolArgs.SafeCut(word, 200)] + "...").Select(c => char.IsControl(c) ? '?' : c));

    //the command with each slash that divides or that a string operation splits on blanked, same length, every other slash kept for the path patterns
    private static string Blanked(string command)
    {
        var chars = command.ToCharArray();
        foreach (Match m in StringMethod().Matches(command))
        {
            Blank(chars, m.Groups["a"]);
            Blank(chars, m.Groups["b"]);
        }
        foreach (Match m in StringOperator().Matches(command))
        {
            if (!ExpressionBefore(command, m.Index, Operand())) continue;
            Blank(chars, m.Groups["a"]);
            if (m.Groups["op"].Value.EndsWith("replace", StringComparison.OrdinalIgnoreCase)) Blank(chars, m.Groups["b"]);
        }
        foreach (Match m in Division().Matches(command))
            if (ExpressionBefore(command, m.Index, Arithmetic())) chars[m.Index] = ' ';
        return new string(chars);
    }

    //a quoted lone slash or backslash, the one string an operation's pattern can be that the path patterns read as the root
    private static void Blank(char[] chars, Group g)
    {
        if (g.Success && g.Length == 3 && g.Value[1] is '/' or '\\') chars[g.Index + 1] = ' ';
    }

    //a statement opened by a value is an expression to PowerShell, where a slash divides and an operator takes strings. a slash inside a relative path cannot root it
    private static bool ExpressionBefore(string command, int at, Regex shape)
    {
        var start = at == 0 ? 0 : command.LastIndexOfAny([';', '\n', '{', '('], at - 1) + 1;
        return shape.IsMatch(Assignment().Replace(command[start..at], "", 1));
    }

    //true when the command's text names gatto's own folder, by its full path or by the names a shell expands to it
    public bool NamesHome(string command)
    {
        if (_home is null) return false;
        if (!OperatingSystem.IsWindows()) return HomeMentions(command).Count > 0;
        var text = command.Replace('/', '\\');
        var full = Regex.Escape(_home[..^1]) + @"(\\|$|[\s""';)|])";
        return Regex.IsMatch(text, full, RegexOptions.IgnoreCase) || _homeFromProfile?.IsMatch(text) == true || HomeVariable().IsMatch(text);
    }

    //true when a command naming gatto's own folder reaches past its held skills and open places, by a two-dot segment or a mention outside them
    public bool NamesHomeOutside(string command, IReadOnlyList<string> skillFolders, IReadOnlyList<string>? openPlaces = null)
    {
        if (_home is null || !NamesHome(command)) return false;
        var posix = !OperatingSystem.IsWindows();
        var text = command.Replace('/', '\\');
        if (posix ? PosixCommandText.Climbs(command) : DotDot().IsMatch(text)) return true;
        var held = skillFolders.Select(f => Path.GetRelativePath(_home, Path.GetFullPath(f))).Where(r => !r.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(r))
            .Concat(openPlaces ?? []).ToList();
        if (posix)
            return HomeMentions(command).Any(rest => !held.Any(folder => Terminate(rest).StartsWith(Terminate(folder), StringComparison.Ordinal)));
        //the full path and the profile spelling take the separator after the home inside their match, the variable leaves it
        var mentions = Regex.Matches(text, Regex.Escape(_home[..^1]) + @"(\\|$|[\s""';)|])", RegexOptions.IgnoreCase)
            .Concat(_homeFromProfile?.Matches(text) ?? Enumerable.Empty<Match>())
            .Select(m => m.Value.EndsWith('\\') ? text[(m.Index + m.Length)..] : "")
            .Concat(HomeVariable().Matches(text).Select(m => text[(m.Index + m.Length)..].TrimStart('\\')));
        return mentions.Any(rest => !held.Any(folder => InFolder(rest, folder)));
    }

    //the rest of a path starts with the folder and then a separator or the end of the path
    private static bool InFolder(string rest, string folder) =>
        rest.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (rest.Length == folder.Length || rest[folder.Length] is '\\' or ' ' or '\t' or '\r' or '\n' or '"' or '\'' or ';' or ')' or '|');

    private static Regex? FromProfile(string? home, string profile)
    {
        if (home is not { Length: > 0 } || profile.Length == 0) return null;
        var tail = Path.GetRelativePath(Path.GetFullPath(profile), Path.GetFullPath(home));
        if (tail == "." || tail.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(tail)) return null;
        return new Regex(@"(~|\$home|\$env:userprofile|%userprofile%)\\" + Regex.Escape(tail) + @"(\\|$|[\s""';)|])", RegexOptions.IgnoreCase);
    }

    private bool StartsWithRoot(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { return false; }
        return Inside(full);
    }

    private static string Terminate(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    //a drive letter and a separator, or a share. each hit is then compared with the working folder and the grants, since a model may spell them in full
    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:\\|(?<![\\\w])\\\\\w")]
    private static partial Regex Rooted();

    //two dots as a whole segment, or a path that starts at the drive's root. one or two letters after a slash are a native flag and pass
    [GeneratedRegex(@"(^|[\s""'=(\\])\.\.($|[\s""'\\;)|])|(^|[\s""'=(])\\($|[\s""';)|]|\w{3,})")]
    private static partial Regex Upward();

    //the home folder and the environment by any of their names, the Env: drive and ${env:} included. a tilde counts only where a path can start
    [GeneratedRegex(@"(^|[\s""'=(])~($|[\s""'\\/])|\$home\b|\$\{env:\\?[\w*?]*\}?|(?:\$|(?<![\w.\-]))env:\\?[\w*?]*|%\w+%|\[(system\.)?environment\]|\$psscriptroot|\$pshome", RegexOptions.IgnoreCase)]
    private static partial Regex Elsewhere();

    //a read of one GATTO_ variable in each spelling Elsewhere screens, named whole after the prefix so MY_GATTO_X is not one. GATTO_HOME holds a path, so neither it nor a wildcard that could match it is one
    [GeneratedRegex(@"(?<![\w.\-])(\$\{env:gatto_(?!home(?![\w*?\[]))\w+(?![\w*?\[])\}|\$?env:\\?gatto_(?!home(?![\w*?\[]))\w+(?![\w*?\[]))|(?<![%\w])%gatto_(?!home%)\w+%|\[(system\.)?environment\]::getenvironmentvariable\(\s*(?<q>['""])gatto_(?!home\k<q>)\w+\k<q>\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex GattoReads();

    //the plain read of the user's, the domain's or the machine's name, which holds no path. a longer name or a wildcard is not one
    [GeneratedRegex(@"\$\{env:(?:username|userdomain|computername)\}|\$env:(?:username|userdomain|computername)(?![\w*?\[])|(?<![%\w])%(?:username|userdomain|computername)%", RegexOptions.IgnoreCase)]
    private static partial Regex SystemReads();

    //a scheme of two letters or more and two slashes, up to a space, a quote or a shell separator. file: names a folder, so it is no URL here
    [GeneratedRegex(@"(?<![\w+.\-])(?!file:)[a-z][a-z0-9+.\-]+://[^\s""'<>|;)`]*", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    //one percent escape of a URL, which the variable screen would read as half of a %name%
    [GeneratedRegex(@"%[0-9a-f]{2}", RegexOptions.IgnoreCase)]
    private static partial Regex PercentEscape();

    //two dots as a whole segment, the upward half of Upward alone
    [GeneratedRegex(@"(^|[\s""'=(\\])\.\.($|[\s""'\\;)|])")]
    private static partial Regex DotDot();

    //the variable that points the home elsewhere, in both spellings
    [GeneratedRegex(@"\$env:gatto_home\b|%gatto_home%", RegexOptions.IgnoreCase)]
    private static partial Regex HomeVariable();

    //an instance call of a string method on a variable that starts its token or on a closed group, its first two arguments when quoted. a static call or a bare word takes paths
    [GeneratedRegex(@"(?:(?<![^\s(=,;{|])\$\w+(?::\w+)?(?:\.\w+(?:\(\))?|\[[^\]\r\n]*\])*|\))\.(?:split|replace|trim|trimstart|trimend|indexof|lastindexof|contains|startswith|endswith)\(\s*(?<a>'[^'\r\n]*'|""[^""\r\n]*"")(?:\s*,\s*(?<b>'[^'\r\n]*'|""[^""\r\n]*""))?", RegexOptions.IgnoreCase)]
    private static partial Regex StringMethod();

    //a string operator with its quoted pattern and the replacement after a comma, which a statement opened by a word hands to the command as arguments
    [GeneratedRegex(@"(?<op>-[ci]?(?:split|join|replace))\s*(?<a>'[^'\r\n]*'|""[^""\r\n]*"")(?:\s*,\s*(?<b>'[^'\r\n]*'|""[^""\r\n]*""))?", RegexOptions.IgnoreCase)]
    private static partial Regex StringOperator();

    //one value as a whole token: a quoted string, a variable with its members and indexes, or a number
    [GeneratedRegex(@"^\s*(?:'[^'\r\n]*'|""[^""\r\n]*""|\$\w+(?::\w+)?(?:\.\w+(?:\(\))?|\[[^\]\r\n]*\])*|\d+(?:\.\d+)?)\s*$")]
    private static partial Regex Operand();

    //numbers and variables joined by arithmetic operators, at least one value and each a whole token, so 7z is a command
    [GeneratedRegex(@"^\s*[-+]?\s*(?:\d+(?:\.\d+)?|\$\w+(?::\w+)?(?:\.\w+(?:\(\))?|\[[^\]\r\n]*\])*)(?:\s*[-+*/%]\s*[-+]?\s*(?:\d+(?:\.\d+)?|\$\w+(?::\w+)?(?:\.\w+(?:\(\))?|\[[^\]\r\n]*\])*))*\s*$")]
    private static partial Regex Arithmetic();

    //a slash after a space with a value after it, the one shape of a division the root pattern reads
    [GeneratedRegex(@"(?<=\s)/(?=\s*[\d$(])")]
    private static partial Regex Division();

    //an assignment that opens a statement, so its value is read as the statement's start
    [GeneratedRegex(@"^\s*\$\w+(?::\w+)?(?:\.\w+|\[[^\]\r\n]*\])*\s*[-+*/%]?=(?!=)\s*")]
    private static partial Regex Assignment();
}
