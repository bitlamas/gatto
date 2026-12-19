using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gatto.Core.Tools;

internal static class Globbing
{
    //keep this list short, a skipped directory hides real files. tmp is in it because test output goes to tmp/testbin, and LooksBinary is the general guard
    private static readonly string[] SkipDirs = { ".git", "bin", "obj", "node_modules", "tmp" };

    public static Regex ToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                sb.Append(".*");
                i++;
                if (i + 1 < glob.Length && (glob[i + 1] == '/' || glob[i + 1] == '\\')) i++; //the slash in **/ is optional, so it also matches zero directories
            }
            else if (c == '*') sb.Append(@"[^/\\]*");
            else if (c == '[' && Class(glob, i) is { } set)
            {
                sb.Append(set.Regex);
                i = set.End;
            }
            else if (c == '?') sb.Append(@"[^/\\]");
            else if (c == '/' || c == '\\') sb.Append(@"[/\\]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase);
    }

    //a bracket class is one character from the set, ! or ^ first inverts it, and the text itself also matches (real folders are named [id])
    private static (string Regex, int End)? Class(string glob, int open)
    {
        var close = glob.IndexOf(']', open + 2);
        if (close < 0) return null;
        var body = glob[(open + 1)..close];
        var negate = body[0] is '!' or '^';
        if (negate) body = body[1..];
        if (body.Length == 0) return null;
        var set = body.Replace(@"\", @"\\").Replace("[", @"\[").Replace("^", @"\^");
        return ($"(?:(?![/\\\\])[{(negate ? "^" : "")}{set}]|{Regex.Escape(glob[open..(close + 1)])})", close);
    }

    //files only by default, a folder asked for comes back ending in a separator
    public static IEnumerable<string> Walk(string root, bool folders = false)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subs, files;
            try
            {
                subs = Listing.Sorted(Directory.GetDirectories(dir));
                files = Listing.Sorted(Directory.GetFiles(dir));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
            {
                continue;   //an unreadable or vanished directory is skipped, the walk continues
            }
            foreach (var sub in subs)
            {
                if (SkipDirs.Contains(Path.GetFileName(sub))) continue;
                if ((new DirectoryInfo(sub).Attributes & FileAttributes.ReparsePoint) != 0) continue;   //skip junction and symlink directories so the walk cannot loop
                stack.Push(sub);
                if (folders) yield return sub + Path.DirectorySeparatorChar;
            }
            foreach (var file in files) yield return file;
        }
    }

    public const string NoMatches = "no matches";

    public static string Capped(List<string> lines, int cap = 200) =>
        lines.Count == 0 ? NoMatches
        : lines.Count <= cap ? string.Join(Environment.NewLine, lines)
        : string.Join(Environment.NewLine, lines.Take(cap)) + Environment.NewLine + $"[capped at {cap} matches]";

    //a NUL byte in the first SniffBytes marks a file as binary, so a grep never reads an assembly as text. a UTF-16 BOM comes first, its text is full of NULs
    public static bool LooksBinary(string path)
    {
        const int SniffBytes = 8192;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[SniffBytes];
            var read = fs.Read(head);
            if (read >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF)))
                return false;   //the BOM check comes first because UTF-16 text is full of NULs
            return head[..read].IndexOf((byte)0) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}

public sealed class GlobTool : ITool
{
    public string Name => "glob";
    public string Description => "Find files and folders by glob pattern (* stays in one folder, ** crosses folders, a folder is listed with a trailing separator); root defaults to the working directory.";
    public JsonElement ParametersSchema => ToolArgs.Schema("""
        {"type":"object","properties":{"pattern":{"type":"string"},"root":{"type":"string"}},"required":["pattern"]}
        """);

    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
    {
        var pattern = ToolArgs.RequiredString(args, "pattern");
        var root = ToolArgs.Resolve(ctx,
            args.TryGetProperty("root", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : ".");
        if (File.Exists(root)) throw new ArgumentException($"root is a file, not a folder: {root}");   //glob lists what a folder holds, and a file named as root exists, so it is not reported missing
        if (!Directory.Exists(root)) throw new ArgumentException($"root not found: {root}");
        var regex = Globbing.ToRegex(pattern);
        var matches = new List<string>();
        foreach (var f in Globbing.Walk(root, folders: true))
        {
            ct.ThrowIfCancellationRequested();
            //a folder is matched by its name without the mark, the pattern a model writes for it has none
            var folder = f.EndsWith(Path.DirectorySeparatorChar);
            var rel = Path.GetRelativePath(root, folder ? f[..^1] : f);
            if (regex.IsMatch(rel))
                matches.Add(folder ? rel + Path.DirectorySeparatorChar : rel);
        }
        matches.Sort(StringComparer.OrdinalIgnoreCase);
        var gloss = matches.Any(m => m.EndsWith(Path.DirectorySeparatorChar))
            ? Plural.Of(matches.Count, "entry", "entries")
            : Plural.Of(matches.Count, "file");
        return Task.FromResult(new ToolResult(Globbing.Capped(matches), Gloss: gloss));
    }
}

public sealed class GrepTool : ITool
{
    public string Name => "grep";
    public string Description => "Search file contents by regex; glob matches the path relative to root, and a slashless pattern like *.cs matches at any depth.";
    public JsonElement ParametersSchema => ToolArgs.Schema("""
        {"type":"object","properties":{"pattern":{"type":"string"},"root":{"type":"string"},"glob":{"type":"string"}},"required":["pattern"]}
        """);

    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct)
    {
        var pattern = ToolArgs.RequiredString(args, "pattern");
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2)); }
        catch (ArgumentException ex) { throw new ArgumentException($"invalid regex: {ex.Message}"); }
        var root = ToolArgs.Resolve(ctx,
            args.TryGetProperty("root", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : ".");
        var single = File.Exists(root);   //a file named as root is searched alone, its rows labelled with its name
        if (!single && !Directory.Exists(root)) throw new ArgumentException($"root not found: {root}");
        Regex? fileFilter = null;
        string? glob = null;
        if (args.TryGetProperty("glob", out var g) && g.ValueKind == JsonValueKind.String)
        {
            glob = g.GetString()!;
            var globStr = glob;
            if (!globStr.Contains('/') && !globStr.Contains('\\')) globStr = "**/" + globStr;
            fileFilter = Globbing.ToRegex(globStr);
        }

        var outLines = new List<string>();
        var totalChars = 0;
        var globMatched = false;
        IEnumerable<string> files = single ? new[] { root } : Globbing.Walk(root);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = single ? Path.GetFileName(file) : Path.GetRelativePath(root, file);
            if (fileFilter is not null && !(single ? MatchesTail(fileFilter, file) : fileFilter.IsMatch(rel))) continue;
            globMatched = true;
            if (Globbing.LooksBinary(file)) continue;
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }
            for (var i = 0; i < lines.Length; i++)
                if (regex.IsMatch(lines[i]))
                {
                    var row = $"{rel}:{i + 1}: {Clip(lines[i].TrimEnd())}";
                    //both caps are ceilings on what is delivered, so the row that would pass one is the one cut and named
                    if (outLines.Count == MaxMatches) return Done(outLines, $"[capped at {MaxMatches} matches]");
                    if (totalChars + row.Length > MaxTotalChars) return Done(outLines, $"[capped at {MaxTotalChars} chars — narrow the pattern or the glob]");
                    outLines.Add(row);
                    totalChars += row.Length;
                }
        }
        //a glob that matched no file gets its own answer, never the one for a pattern absent from files
        if (!globMatched && glob is not null)
            return Task.FromResult(new ToolResult($"no file under the root matches the glob {glob}", Gloss: Plural.Of(0, "file")));
        return Task.FromResult(new ToolResult(Globbing.Capped(outLines), Gloss: Plural.Of(outLines.Count, "match", "matches")));
    }

    //a file root has no path below it, so the glob is tried on each ending of its path, its name alone included
    private static bool MatchesTail(Regex filter, string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = parts.Length - 1; i >= 0; i--)
            if (filter.IsMatch(string.Join(Path.DirectorySeparatorChar, parts[i..]))) return true;
        return false;
    }

    //all three bounds matter, a match count cap alone still lets a few enormous lines through
    internal const int MaxMatches = 200;
    internal const int MaxLineChars = 300;    //path:line is the payload, and the model can read_file for more
    internal const int MaxTotalChars = 50_000;   //the same budget read_file and shell use

    private static string Clip(string line) =>
        line.Length <= MaxLineChars ? line : line[..SafeCut(line, MaxLineChars)] + "…";

    //a cut index that keeps a surrogate pair together, so the result JSON never holds a lone surrogate
    private static int SafeCut(string s, int cut) => char.IsHighSurrogate(s[cut - 1]) ? cut - 1 : cut;

    private static Task<ToolResult> Done(List<string> lines, string why) =>
        Task.FromResult(new ToolResult(
            string.Join(Environment.NewLine, lines) + Environment.NewLine + why,
            Gloss: Plural.Of(lines.Count, "match", "matches")));
}
