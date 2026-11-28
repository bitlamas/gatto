using System.Text;
using System.Text.RegularExpressions;

namespace Gatto.Core.Skills;

//what gatto reads from a SKILL.md: its name, one line that says what it is for, the body, and the other keys it read and does not act on
public sealed partial record SkillFile(string Name, string Description, string Body, IReadOnlyList<string> OtherKeys)
{
    //why a file is not a skill, each said after "not read: " on its row of /skills
    public const string Empty = "SKILL.md is empty";
    public const string Unclosed = "the frontmatter has no closing line";
    public const string Unparsed = "the frontmatter does not parse";
    public const string Untypable = "its name cannot be typed as a command";

    //a file another editor saved with a byte order mark reads as the same file without it
    private const char ByteOrderMark = (char)0xFEFF;

    //frontmatter is read without a YAML library: a top-level key and value, a quoted value, and a block value for the description alone
    public static SkillFile? Parse(string text, string folderName, out string? reason)
    {
        reason = null;
        if (text.Length > 0 && text[0] == ByteOrderMark) text = text[1..];
        text = text.Replace("\r", "");
        if (text.Trim().Length == 0) { reason = Empty; return null; }

        var lines = text.Split('\n');
        string? name = null, description = null;
        var others = new List<string>();
        var bodyStart = 0;
        //blank lines ahead of the opening line are no body, so a file that starts with one still has its frontmatter read
        var open = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (lines[open].TrimEnd() == "---")
        {
            var close = Array.FindIndex(lines, open + 1, l => l.TrimEnd() == "---");
            if (close < 0) { reason = Unclosed; return null; }
            if (!ReadFrontmatter(lines[(open + 1)..close], ref name, ref description, others)) { reason = Unparsed; return null; }
            bodyStart = close + 1;
        }

        var body = string.Join('\n', lines[bodyStart..]);
        var finalName = SkillName.Valid(name) ? name! : SkillName.Valid(folderName) ? folderName : null;
        if (finalName is null) { reason = Untypable; return null; }
        var line = description is { Length: > 0 } d ? d : FirstLine(body);
        return new SkillFile(finalName, OneLine(line), body, others);
    }

    private static bool ReadFrontmatter(string[] lines, ref string? name, ref string? description, List<string> others)
    {
        var sawKey = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Trim().Length == 0 || raw.TrimStart().StartsWith('#')) continue;
            //an indented line or a list item at the margin belongs to the key above it, and a list with no key above is no mapping
            if (Continues(raw))
            {
                if (!sawKey && !char.IsWhiteSpace(raw[0])) return false;
                continue;
            }
            var m = KeyLine().Match(raw);
            if (!m.Success) return false;
            sawKey = true;
            var key = m.Groups[1].Value;
            var value = m.Groups[2].Value.Trim();
            string? read;
            if (BlockMark().IsMatch(value))
            {
                var parts = new List<string>();
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    i++;
                    if (lines[i].Trim().Length > 0) parts.Add(lines[i].Trim());
                }
                read = key == "description" ? string.Join(' ', parts) : null;
            }
            else if (!Unquoted(value, out read)) return false;
            else if (value.Length == 0 || value[0] is not ('"' or '\''))
            {
                //a plain value goes on over the indented lines under it, a list under the key included, which is no value of the key
                var parts = read is { Length: > 0 } ? new List<string> { read } : [];
                while (i + 1 < lines.Length && lines[i + 1].Length > 0 && char.IsWhiteSpace(lines[i + 1][0]) && !lines[i + 1].TrimStart().StartsWith('-'))
                {
                    i++;
                    parts.Add(Uncommented(lines[i].Trim()));
                }
                read = string.Join(' ', parts.Where(p => p.Length > 0));
            }

            if (key == "name") name = read;
            else if (key == "description") description = read;
            else if (!others.Contains(key, StringComparer.Ordinal)) others.Add(key);
        }
        return true;
    }

    private static bool Continues(string raw) => char.IsWhiteSpace(raw[0]) || raw == "-" || raw.StartsWith("- ", StringComparison.Ordinal);

    //a value in double or single quotes loses them and any comment after them, a plain value loses a comment, and a quote left open does not parse
    private static bool Unquoted(string value, out string? read)
    {
        read = Uncommented(value);
        if (value.Length == 0 || value[0] is not ('"' or '\'')) return true;
        var q = value[0];
        var end = 1;
        while (end < value.Length)
        {
            if (q == '"' && value[end] == '\\') { end += 2; continue; }
            if (value[end] == q && q == '\'' && end + 1 < value.Length && value[end + 1] == '\'') { end += 2; continue; }
            if (value[end] == q) break;
            end++;
        }
        if (end >= value.Length) return false;
        var after = value[(end + 1)..].Trim();
        if (after.Length > 0 && after[0] != '#') return false;
        var inner = value[1..end];
        read = q == '"' ? inner.Replace("\\\"", "\"").Replace("\\\\", "\\") : inner.Replace("''", "'");
        return true;
    }

    //a plain value ends where a space and a hash begin a comment
    private static string Uncommented(string plain)
    {
        var at = plain.IndexOf(" #", StringComparison.Ordinal);
        return (at >= 0 ? plain[..at] : plain).TrimEnd();
    }

    private static string FirstLine(string body)
    {
        foreach (var l in body.Split('\n'))
            if (l.Trim().Length > 0) return l.Trim();
        return "";
    }

    private static string OneLine(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^([A-Za-z0-9_\-.]+)\s*:(?:\s+(.*)|)$")]
    private static partial Regex KeyLine();

    //a literal or folded block, with its optional chomping and indent marks
    [GeneratedRegex(@"^[|>][+\-]?[0-9]?$")]
    private static partial Regex BlockMark();
}
