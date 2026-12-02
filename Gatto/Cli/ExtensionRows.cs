using System.Text.Json;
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
        string? servingSource, IReadOnlySet<string> vettedHashes, IReadOnlySet<string> offOnDisk)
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
                Origin: OriginOf(loaded is not null || src is null ? ledger.HashOf(name) : ExtensionHost.HashOrNull(src), vettedHashes)));
        }
        foreach (var (name, src) in disk)
        {
            if (known.Contains(name)) continue;
            rows.Add(new ExtensionView(name, !offOnDisk.Contains(name) && !armed.IsRemoved(name), false, false, null, false, [], [], [],
                RemovedHere: armed.IsRemoved(name), AddedSinceLaunch: true, Origin: OriginOf(ExtensionHost.HashOrNull(src), vettedHashes)));
        }
        return rows;
    }

    //the rows of a home no launch has read, the folder joined with the off list: on is what the next launch loads, so it wears the tick
    public static IReadOnlyList<ExtensionView> AtRest(string extensionsDir, IReadOnlySet<string> vettedHashes, IReadOnlySet<string> off) =>
        [.. OnDisk(extensionsDir).Select(p => new ExtensionView(p.Key, !off.Contains(p.Key), !off.Contains(p.Key), false, null, false, [], [], [],
            Origin: OriginOf(ExtensionHost.HashOrNull(p.Value), vettedHashes)))];

    //a row whose code runs from the launch keeps the origin of what the launch read, so a file deleted or edited since does not change what runs
    private static string? OriginOf(string? hash, IReadOnlySet<string> vettedHashes) =>
        hash is not null && vettedHashes.Contains(hash) ? Vetted : null;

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
