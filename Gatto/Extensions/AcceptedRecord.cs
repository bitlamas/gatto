using System.Text.Json;
using System.Text.Json.Nodes;
using Gatto.Core.Home;

namespace Gatto.Extensions;

//the record as read: the content hash each name was accepted at, or null when the file is there and does not read
public sealed record AcceptedRead(IReadOnlyDictionary<string, string>? Entries)
{
    public bool Unreadable => Entries is null;

    //a yes covers one name at the bytes it was given for and at no others
    public bool Holds(string name, string contentHash) => Entries is not null && Entries.TryGetValue(name, out var at) && at == contentHash;

    public bool Names(string name) => Entries is not null && Entries.ContainsKey(name);
}

//extensions/.accepted.json, the user's yes to a source no origin vouches for, by name and content hash, written whole under a lock of its own
public static class AcceptedRecord
{
    public const string FileName = ".accepted.json";
    public const string LockName = ".accepted.lock";
    public const string NotRead = ".accepted.json was not read, so it accepts nothing";
    private const int Format = 1;

    public static string PathIn(string home) => Path.Combine(home, "extensions", FileName);

    //an absent file is an empty record, and any file that does not hold format 1 in its exact shape is unreadable
    public static AcceptedRead Read(string home)
    {
        string text;
        try { text = File.ReadAllText(PathIn(home)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(null); }
        return new(Parse(text));
    }

    private static Dictionary<string, string>? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetInt32(out var n) || n != Format
                || !root.TryGetProperty("accepted", out var list) || list.ValueKind != JsonValueKind.Object)
                return null;
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in list.EnumerateObject())
                if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: 64 } hash || !entries.TryAdd(p.Name, hash)) return null;
            return entries;
        }
        catch (JsonException) { return null; }
    }

    //one name set at one hash under the record's lock. a record that does not read is replaced, since it accepted nothing
    public static void Accept(string home, string name, string contentHash)
    {
        var dir = Path.Combine(home, "extensions");
        Directory.CreateDirectory(dir);
        using var held = HomeLock.Acquire(Path.Combine(dir, LockName));
        var entries = new Dictionary<string, string>(Read(home).Entries ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase) { [name] = contentHash };
        var accepted = new JsonObject();
        foreach (var (key, hash) in entries.OrderBy(e => e.Key, StringComparer.Ordinal)) accepted[key] = hash;
        var path = PathIn(home);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, new JsonObject { ["format"] = Format, ["accepted"] = accepted }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            FileRetry.Retried(() => File.Move(tmp, path, overwrite: true));
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }   //best effort, a failed delete must not replace the write error
        }
    }
}
