using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gatto.Core.Repos;

//one extension an index offers, every text raw and bounded in characters, since a face cuts it in cells when it draws
public sealed record IndexEntry(string Name, string Description, string? Licence, int Api, string Sha256);

//an entry left out: its name as the index wrote it, or its position when it has none, and the rule it broke
public sealed record EntryNotRead(string Which, string Rule);

public enum IndexFailureKind { NotValid, Format, TooMany }

//an index that did not read at all, with the format value as written when that is the reason
public sealed record IndexFailure(IndexFailureKind Kind, string? Format = null);

public sealed record IndexRead(IReadOnlyList<IndexEntry> Entries, IReadOnlyList<EntryNotRead> NotRead, IndexFailure? Failure)
{
    public static IndexRead Failed(IndexFailure f) => new([], [], f);
}

//index.json at a repository's root, read rule by rule: an entry that breaks one is left out and named, the rest still read
public static class RepoIndex
{
    public const int MaxEntries = 500;
    public const int MaxChars = 4096;

    public const string RuleNotObject = "not an object";
    public const string RuleName = "name is not a to z, 0 to 9 and _, at most 64";
    public const string RuleDevice = "name is a device name";
    public const string RuleTwice = "name appears twice";
    public const string RuleSha = "sha256 is not 64 hex characters";
    public const string RuleApi = "api is not a whole number of 1 or more";
    public const string RuleDescription = "description is not text";
    public const string RuleLicence = "licence is not text";

    private static readonly Regex NameRule = new(@"\A[a-z0-9_]{1,64}\z");
    private static readonly Regex ShaRule = new(@"\A[0-9A-Fa-f]{64}\z");

    public static IndexRead Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) utf8 = utf8[3..];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(utf8.ToArray()); }
        catch (JsonException) { return IndexRead.Failed(new(IndexFailureKind.NotValid)); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format))
                return IndexRead.Failed(new(IndexFailureKind.NotValid));
            if (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var f) || f != 1)
                return IndexRead.Failed(new(IndexFailureKind.Format, Bound(format.ValueKind == JsonValueKind.String ? format.GetString()! : format.GetRawText())));
            if (!root.TryGetProperty("extensions", out var list) || list.ValueKind != JsonValueKind.Array)
                return IndexRead.Failed(new(IndexFailureKind.NotValid));
            if (list.GetArrayLength() > MaxEntries) return IndexRead.Failed(new(IndexFailureKind.TooMany));

            var read = new List<(int At, IndexEntry Entry)>();
            var notRead = new List<(int At, EntryNotRead Why)>();
            var at = 0;
            foreach (var e in list.EnumerateArray())
            {
                at++;
                var (entry, why) = Entry(e, at);
                if (entry is not null) read.Add((at, entry));
                else notRead.Add((at, why!));
            }
            //both entries of a name the index holds twice are left out, since neither can be told from the other
            var twice = read.GroupBy(r => r.Entry.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
            foreach (var t in twice) notRead.Add((t.At, new EntryNotRead(t.Entry.Name, RuleTwice)));
            return new IndexRead(
                [.. read.Except(twice).Select(r => r.Entry)],
                [.. notRead.OrderBy(n => n.At).Select(n => n.Why)],
                null);
        }
    }

    private static (IndexEntry?, EntryNotRead?) Entry(JsonElement e, int at)
    {
        var position = "entry " + at;
        if (e.ValueKind != JsonValueKind.Object) return (null, new(position, RuleNotObject));
        var which = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? Bound(n.GetString()!) : position;
        if (which == position || !NameRule.IsMatch(which)) return (null, new(which, RuleName));
        if (IsDevice(which)) return (null, new(which, RuleDevice));
        if (!e.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String || !ShaRule.IsMatch(sha.GetString()!))
            return (null, new(which, RuleSha));
        if (!e.TryGetProperty("api", out var api) || api.ValueKind != JsonValueKind.Number || !api.TryGetInt32(out var level) || level < 1)
            return (null, new(which, RuleApi));
        string description = "";
        if (e.TryGetProperty("description", out var d))
        {
            if (d.ValueKind != JsonValueKind.String) return (null, new(which, RuleDescription));
            description = Bound(d.GetString()!);
        }
        string? licence = null;
        if (e.TryGetProperty("licence", out var l))
        {
            if (l.ValueKind != JsonValueKind.String) return (null, new(which, RuleLicence));
            licence = Bound(l.GetString()!);
        }
        return (new IndexEntry(which, description, licence, level, sha.GetString()!.ToLowerInvariant()), null);
    }

    //a name an index may hold, so a typed name that is none is refused before anything is fetched
    public static bool IsName(string name) => NameRule.IsMatch(name) && !IsDevice(name);

    //a name Windows reserves for a device, which no file of that name can be
    public static bool IsDevice(string name) =>
        name is "con" or "prn" or "aux" or "nul"
        || (name.Length == 4 && (name.StartsWith("com", StringComparison.Ordinal) || name.StartsWith("lpt", StringComparison.Ordinal)) && char.IsAsciiDigit(name[3]));

    private static string Bound(string s) => s.Length <= MaxChars ? s : s[..MaxChars];
}
