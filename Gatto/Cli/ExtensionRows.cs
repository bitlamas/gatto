using System.Security.Cryptography;
using System.Text.Json;
using Gatto.Core.Repos;
using Gatto.Core.Tools;
using Gatto.Extensions;
using Gatto.Repl.Prompts;

namespace Gatto.Cli;

//the /extensions rows: the folder read at each view joined with what the launch learned, so a file that came, went or changed since shows as such
public static class ExtensionRows
{
    public const string Vetted = "gatto";

    //the launch's names in their order, then each source the launch never saw in the folder's order
    public static IReadOnlyList<ExtensionView> Build(string extensionsDir, ExtensionLedger ledger, ArmedSources armed,
        IReadOnlyList<LoadedExtension> committed, Func<string, IReadOnlyList<string>> toolsOf, Func<string, IReadOnlyList<string>> commandsOf,
        string? servingSource, OriginFacts origins, IReadOnlySet<string> offOnDisk)
    {
        var disk = OnDisk(extensionsDir);
        var rows = new List<ExtensionView>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ledger.Names)
        {
            known.Add(name);
            var loaded = committed.FirstOrDefault(e => e.Name == name);
            disk.TryGetValue(name, out var src);
            //an unloaded source whose file is gone left nothing running, so it leaves the list
            if (src is null && loaded is null && !armed.IsRemoved(name)) continue;
            var changed = src is not null && loaded is not null && ledger.HashOf(name) is { } then
                && ExtensionHost.HashOrNull(src) is { } now && now != then;
            rows.Add(new ExtensionView(name, armed.IsOn(name), loaded is not null, ledger.IsOff(name), ledger.ErrorOf(name),
                servingSource == name, toolsOf(name), commandsOf(name), [.. loaded?.Registrations.Endpoints.Select(e => e.Name) ?? []],
                RemovedHere: armed.IsRemoved(name),
                GoneFromDisk: src is null && loaded is not null,
                ChangedSinceLaunch: changed,
                Origin: origins.Of(name, loaded is not null || src is null ? ledger.HashOf(name) : ExtensionHost.HashOrNull(src), src, extensionsDir),
                Unaccepted: ledger.IsUnaccepted(name)
                    || (loaded is null && ledger.IsOff(name) && src is not null && !origins.Accepts(name, ExtensionHost.HashOrNull(src), src, extensionsDir))));
        }
        foreach (var (name, src) in disk)
        {
            if (known.Contains(name)) continue;
            rows.Add(new ExtensionView(name, !offOnDisk.Contains(name) && !armed.IsRemoved(name), false, false, null, false, [], [], [],
                RemovedHere: armed.IsRemoved(name), AddedSinceLaunch: true, Origin: origins.Of(name, ExtensionHost.HashOrNull(src), src, extensionsDir),
                Unaccepted: !origins.Accepts(name, ExtensionHost.HashOrNull(src), src, extensionsDir)));
        }
        return rows;
    }

    //the rows of a home no launch has read, the folder joined with the off list: on is what the next launch loads, so it wears the tick
    public static IReadOnlyList<ExtensionView> AtRest(string extensionsDir, OriginFacts origins, IReadOnlySet<string> off) =>
        [.. OnDisk(extensionsDir).Select(p =>
        {
            var accepted = origins.Accepts(p.Key, ExtensionHost.HashOrNull(p.Value), p.Value, extensionsDir);
            return new ExtensionView(p.Key, !off.Contains(p.Key), !off.Contains(p.Key) && accepted, false, null, false, [], [], [],
                Origin: origins.Of(p.Key, ExtensionHost.HashOrNull(p.Value), p.Value, extensionsDir), Unaccepted: !accepted);
        })];



    //one entry per name, the first discovery gives, a file before a folder, since a file and a folder of one name are one row
    public static Dictionary<string, ExtensionSource> OnDisk(string extensionsDir)
    {
        var byName = new Dictionary<string, ExtensionSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in ExtensionDiscovery.Discover(extensionsDir, _ => { }))
            byName.TryAdd(src.Name, src);
        return byName;
    }

    //the off list as gatto.json holds it now, read leniently at each view, so a file another process is writing reads as nothing off
    public static IReadOnlySet<string> OffOnDisk(string home)
    {
        var off = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "gatto.json")));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("extensions_off", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var e in list.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } n) off.Add(n);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return off;
    }
}

//what an origin is read from: the vetted hashes, the install record and the repositories gatto.json holds, each read at the view
public sealed record OriginFacts(IReadOnlySet<string> VettedHashes, InstalledRead Record, IReadOnlySet<string> Repos, AcceptedRead Accepted)
{
    //the record and the repositories as the home holds them now, a gatto.json that does not read leaving no repository added
    public static OriginFacts At(string home, IReadOnlySet<string> vettedHashes)
    {
        IReadOnlyList<string> repos;
        try { repos = ExtensionRepos.ReadAdded(home); }
        catch (Gatto.Core.GattoConfigException) { repos = []; }
        return new(vettedHashes, InstalledRecord.Read(home), new HashSet<string>(repos, StringComparer.Ordinal), AcceptedRecord.Read(home));
    }

    public static OriginFacts Vetted(IReadOnlySet<string> vettedHashes) =>
        new(vettedHashes, new InstalledRead(new Dictionary<string, Installed>()), new HashSet<string>(), new AcceptedRead(new Dictionary<string, string>()));

    //gatto for a vetted hash, the repository when the record names one still added and the file's bytes are the recorded ones, else unknown. a record that does not read leaves every origin unknown
    public string? Of(string name, string? vetHash, ExtensionSource? src, string extensionsDir)
    {
        if (Record.Unreadable) return null;
        if (vetHash is not null && VettedHashes.Contains(vetHash)) return ExtensionRows.Vetted;
        if (Record.Of(name) is not { } at || !Repos.Contains(at.Repo) || src is null) return null;
        //a folder of that name is not what the record installed
        if (!string.Equals(Path.GetDirectoryName(src.EntryPath), Path.TrimEndingDirectorySeparator(extensionsDir), StringComparison.OrdinalIgnoreCase)) return null;
        return Sha256Of(src.EntryPath) == at.Sha256 ? at.Repo : null;
    }

    //a source a launch may run: an origin vouches for it, or the user said yes to this name at these bytes
    public bool Accepts(string name, string? hash, ExtensionSource src, string extensionsDir) =>
        Of(name, hash, src, extensionsDir) is not null || (hash is not null && Accepted.Holds(name, hash));

    //the raw bytes as they sit on disk now, never the launch's hash, so an edit since shows as unknown
    internal static string? Sha256Of(string path)
    {
        try { return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}