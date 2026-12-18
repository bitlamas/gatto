using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gatto.Core.Home;

namespace Gatto.Extensions;

//extensions/.cache/.emitted.json, the sha256 of each DLL this host emitted, so a cached DLL with other bytes is never loaded
internal static class EmittedRecord
{
    public const string FileName = ".emitted.json";
    public const string LockName = ".emitted.lock";
    private const int Format = 1;

    //true when the record names this DLL at the bytes on disk now. a record or a DLL that does not read holds nothing
    public static bool Holds(string cacheDir, string dllPath)
    {
        try { return Read(cacheDir).TryGetValue(Path.GetFileName(dllPath), out var at) && at == Sha256Of(File.ReadAllBytes(dllPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string Sha256Of(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    //one name set under the record's lock, the names of DLLs no longer in the folder dropped, a record that does not read replaced
    public static void Write(string cacheDir, string dllName, string sha256)
    {
        using var held = HomeLock.Acquire(Path.Combine(cacheDir, LockName));
        var entries = Read(cacheDir).Where(e => File.Exists(Path.Combine(cacheDir, e.Key)))
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase);
        entries[dllName] = sha256;
        var emitted = new JsonObject();
        foreach (var (name, sha) in entries.OrderBy(e => e.Key, StringComparer.Ordinal)) emitted[name] = sha;
        var path = Path.Combine(cacheDir, FileName);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, new JsonObject { ["format"] = Format, ["emitted"] = emitted }.ToJsonString());
            FileRetry.Retried(() => File.Move(tmp, path, overwrite: true));
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }   //best effort, a failed delete must not replace the write error
        }
    }

    private static Dictionary<string, string> Read(string cacheDir)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(cacheDir, FileName)));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetInt32(out var n) || n != Format
                || !root.TryGetProperty("emitted", out var list) || list.ValueKind != JsonValueKind.Object) return entries;
            foreach (var p in list.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: 64 } sha) entries[p.Name] = sha;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return entries;
    }
}
