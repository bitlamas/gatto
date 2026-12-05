using System.Text.Json;
using System.Text.Json.Nodes;
using Gatto.Core.Home;

namespace Gatto.Core.Repos;

//the repository an extension was installed from and the sha256 it was installed at
public sealed record Installed(string Repo, string Sha256);

//the record as read: its entries, or null when the file is there and does not read, which is a state of its own
public sealed record InstalledRead(IReadOnlyDictionary<string, Installed>? Entries)
{
    public bool Unreadable => Entries is null;

    public Installed? Of(string name) => Entries is not null && Entries.TryGetValue(name, out var e) ? e : null;
}

//extensions/.installed.json, the one answer to which repository a file came from, written whole under a lock of its own
public static class InstalledRecord
{
    public const string FileName = ".installed.json";
    public const string LockName = ".installed.lock";
    public const string NotRead = ".installed.json was not read";
    private const int Format = 1;

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string PathIn(string home) => Path.Combine(home, "extensions", FileName);

    //an absent file is an empty record, and any file that does not hold format 1 in its exact shape is unreadable
    public static InstalledRead Read(string home)
    {
        string text;
        try { text = File.ReadAllText(PathIn(home)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(new Dictionary<string, Installed>(StringComparer.OrdinalIgnoreCase)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(null); }
        return new(Parse(text));
    }

    private static Dictionary<string, Installed>? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetInt32(out var n) || n != Format
                || !root.TryGetProperty("installed", out var list) || list.ValueKind != JsonValueKind.Object)
                return null;
            //keys fold case as the folder's file names do, so one name held twice is no record gatto can trust
            var entries = new Dictionary<string, Installed>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in list.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object
                    || !p.Value.TryGetProperty("repo", out var r) || r.ValueKind != JsonValueKind.String || !RepoAddress.TryParseShort(r.GetString(), out var repo)
                    || !p.Value.TryGetProperty("sha256", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not { Length: 64 } sha
                    || !entries.TryAdd(p.Name, new Installed(repo.Text, sha.ToLowerInvariant())))
                    return null;
            }
            return entries;
        }
        catch (JsonException) { return null; }
    }

    //read, edit and write under the record's lock, so two adds at once lose no entry. false when the record does not read, which is never overwritten
    public static bool Write(string home, Action<Dictionary<string, Installed>> edit)
    {
        var dir = Path.Combine(home, "extensions");
        Directory.CreateDirectory(dir);
        using var held = HomeLock.Acquire(Path.Combine(dir, LockName));
        if (Read(home).Entries is not { } now) return false;
        var entries = new Dictionary<string, Installed>(now, StringComparer.OrdinalIgnoreCase);
        edit(entries);
        var installed = new JsonObject();
        foreach (var (name, e) in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
            installed[name] = new JsonObject { ["repo"] = e.Repo, ["sha256"] = e.Sha256 };
        var root = new JsonObject { ["format"] = Format, ["installed"] = installed };
        var path = PathIn(home);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, root.ToJsonString(WriteOptions));
            FileRetry.Retried(() => File.Move(tmp, path, overwrite: true));
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }   //best effort, a failed delete must not replace the write error
        }
        return true;
    }
}
