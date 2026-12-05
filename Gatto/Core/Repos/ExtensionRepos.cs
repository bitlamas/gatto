using System.Text.Json;
using Gatto.Core.Home;

namespace Gatto.Core.Repos;

//the repository verbs, each a function of the home, the fetch and the two terminal facts, returning rows and never writing to a console
public static partial class ExtensionRepos
{
    public const string NoneAdded = "no repository added";
    public const string AccessLine = "extensions run inside gatto and share the same access to your system";
    public const string AddForm = "repo add <owner>/<repo>";
    public const string OnDiskMark = "on disk";
    public const string ChangedMark = "changed";

    //every added repository's index, read again at each call, one heading per repository carrying what it offers and what the home holds of it
    public static async Task<RepoResult> List(string home, Fetch fetch, int hostApi, bool sessionVariable, bool stdinRedirected, CancellationToken ct)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return RepoResult.Refusal;
        var added = ReadAdded(home);
        if (added.Count == 0) return new(RepoOutcome.Done, [RepoLine.Of(NoneAdded, Tone.Dim), new RepoLine([new Part(AddForm, PartKind.Command)], Tone.Dim)]);
        var record = InstalledRecord.Read(home);
        var disk = OnDisk(Path.Combine(home, "extensions"));
        var lines = new List<RepoLine>();
        var failed = false;
        foreach (var text in added)
        {
            RepoAddress.TryParseShort(text, out var a);
            var (index, failure, why) = await ReadIndexAsync(a, fetch, ct).ConfigureAwait(false);
            //a stop leaves the repositories after it unread, said by the row of the one it stopped on
            if (why == IndexMiss.Stopped) { lines.AddRange(failure); return new(RepoOutcome.Failed, lines); }
            if (index is null)
            {
                failed = true;
                //a row that names the repository stands alone, an index that did not read goes under its heading
                if (why == IndexMiss.Fetch) lines.AddRange(failure);
                else { lines.Add(RepoLine.Of(a.Text)); lines.AddRange(failure.Select(f => f with { Indent = 1 })); }
                continue;
            }
            if (index.Entries.Count == 0 && index.NotRead.Count == 0) { lines.Add(RepoLine.Of(a.Text + " offers nothing", Tone.Dim)); continue; }
            if (index.Entries.Count == 0)
            {
                lines.Add(RepoLine.Of(a.Text));
                lines.Add(RepoLine.Of(a.Text + " offers nothing", Tone.Dim, 1));
            }
            else
            {
                //what is installed comes first, then by name
                RepoEntry[] entries = [.. index.Entries.Select(e => Entry(e, a, record, disk, hostApi))
                    .OrderByDescending(e => e.Installed).ThenBy(e => e.Name, StringComparer.Ordinal)];
                lines.Add(new RepoLine([new Part(a.Text, PartKind.Repo),
                    new Part($", {entries.Count(e => e.Installed)} of {entries.Length} installed", PartKind.Aside)]) { Entries = entries });
            }
            lines.AddRange(NotReadLines(index, 1));
        }
        return new(failed ? RepoOutcome.Failed : RepoOutcome.Done, lines);
    }

    //installed from this repository with its file there, on disk otherwise, changed when the index moved past the record, and the api this gatto lacks
    private static RepoEntry Entry(IndexEntry e, RepoAddress a, InstalledRead record, (HashSet<string> Files, HashSet<string> Folders) disk, int hostApi)
    {
        var marks = new List<string>();
        var rec = record.Of(e.Name) is { } r && r.Repo == a.Text ? r : null;
        var file = disk.Files.Contains(e.Name + ".csx");
        var installed = rec is not null && file;
        if (!installed && (file || disk.Folders.Contains(e.Name))) marks.Add(OnDiskMark);
        if (installed && rec!.Sha256 != e.Sha256) marks.Add(ChangedMark);
        if (e.Api > hostApi) marks.Add("needs api " + e.Api);
        return new(e.Name, e.Description, installed, string.Join(", ", marks));
    }

    //the folder's top-level files and folders by name, letter case ignored, so a name on disk is seen however it is spelled
    private static (HashSet<string> Files, HashSet<string> Folders) OnDisk(string dir)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return (files, folders);
        foreach (var f in Directory.EnumerateFiles(dir)) files.Add(Path.GetFileName(f));
        foreach (var d in Directory.EnumerateDirectories(dir)) folders.Add(Path.GetFileName(d));
        return (files, folders);
    }

    //the repositories gatto.json holds now, read from disk at each call, and a home with no gatto.json has none and gains no file
    public static IReadOnlyList<string> ReadAdded(string home)
    {
        var path = Path.Combine(home, "gatto.json");
        if (!File.Exists(path)) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? GattoConfig.ReadExtensionRepos(doc.RootElement) : [];
        }
        catch (JsonException ex) { throw new GattoConfigException($"gatto.json is not valid JSON: {ex.Message}"); }
    }

    //fetches nothing and arms nothing, so it runs under either fact
    public static RepoResult RepoList(string home) =>
        ReadAdded(home) is { Count: > 0 } added
            ? new(RepoOutcome.Done, [.. added.Select(r => RepoLine.Of(r))])
            : new(RepoOutcome.Done, [RepoLine.Of(NoneAdded, Tone.Dim)]);

    public static async Task<RepoResult> RepoAdd(string home, string typed, Fetch fetch, bool sessionVariable, bool stdinRedirected, CancellationToken ct)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return RepoResult.Refusal;
        if (!RepoAddress.TryParse(typed, out var a)) return new(RepoOutcome.Usage, [RepoLine.Of(RepoAddress.Form, Tone.Warn)]);
        if (ReadAdded(home).Contains(a.Text)) return new(RepoOutcome.Done, [RepoLine.Of(a.Text + " is already added")]);
        var (index, failure, _) = await ReadIndexAsync(a, fetch, ct).ConfigureAwait(false);
        if (index is null) return new(RepoOutcome.Failed, failure);
        //the home is touched only once the index reads, so a refused or broken add leaves it as it was
        if (!File.Exists(Path.Combine(home, "gatto.json"))) GattoHome.EnsureInitialized(home);
        GattoConfigWriter.AddRepo(home, a.Text);
        var lines = new List<RepoLine>
        {
            new([new Part("added "), new Part(a.Text, PartKind.Repo), new Part(index.Entries.Count == 0 ? ", offers nothing"
                : $", {Plural.Of(index.Entries.Count, "extension")} available", PartKind.Aside)]),
        };
        lines.AddRange(NotReadLines(index, 0));
        lines.Add(RepoLine.Of(AccessLine, Tone.Dim));
        return new(RepoOutcome.Done, lines);
    }

    //leaves every installed file and its record, so adding the repository again restores both
    public static RepoResult RepoRemove(string home, string typed, bool sessionVariable, bool stdinRedirected)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return RepoResult.Refusal;
        if (!RepoAddress.TryParse(typed, out var a)) return new(RepoOutcome.Usage, [RepoLine.Of(RepoAddress.Form, Tone.Warn)]);
        if (!ReadAdded(home).Contains(a.Text)) return new(RepoOutcome.Failed, [RepoLine.Of(a.Text + " is not added")]);
        GattoConfigWriter.RemoveRepo(home, a.Text);
        return new(RepoOutcome.Done, [RepoLine.Of("removed " + a.Text)]);
    }

    //one GET of the index and its parse, the index or the rows that say why not, and a cancel stops here with its own row
    internal static async Task<(IndexRead? Index, IReadOnlyList<RepoLine> Failure, IndexMiss Why)> ReadIndexAsync(RepoAddress a, Fetch fetch, CancellationToken ct, int indent = 0)
    {
        FetchOutcome got;
        try { got = await fetch(a.Raw("index.json"), RepoClient.IndexCap, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (null, [RepoLine.Of(a.Text + " not read, stopped", Tone.Warn, indent)], IndexMiss.Stopped); }
        if (Miss(got, a, $"the index of {a.Text} is larger than gatto reads", indent) is { } why) return (null, [why], IndexMiss.Fetch);
        var read = RepoIndex.Parse(got.Bytes);
        if (read.Failure is not { } f) return (read, [], IndexMiss.None);
        return (null, [f.Kind switch
        {
            IndexFailureKind.Format => new RepoLine([new Part("index not read: format "), new Part(f.Format ?? "", PartKind.Format), new Part(", this gatto reads 1")], Tone.Warn, indent),
            IndexFailureKind.TooMany => RepoLine.Of("index not read: too many entries", Tone.Warn, indent),
            _ => RepoLine.Of("index not read: not a valid index", Tone.Warn, indent),
        }], IndexMiss.Index);
    }

    //the row a GET that brought no bytes answers, null when it brought them, the too-large row being the caller's since an index and a file word it apart
    internal static RepoLine? Miss(FetchOutcome got, RepoAddress a, string tooLarge, int indent = 0) => got.Kind switch
    {
        FetchKind.Bytes => null,
        FetchKind.Status => RepoLine.Of($"{a.Text} answered {got.Status}", Tone.Warn, indent),
        FetchKind.NoAnswer => RepoLine.Of(a.Text + " did not answer", Tone.Warn, indent),
        FetchKind.TooLarge => RepoLine.Of(tooLarge, Tone.Warn, indent),
        _ => got.RedirectHost is { } host
            ? new RepoLine([new Part(a.Text + " answered with a redirect to "), new Part(host, PartKind.Host), new Part(", which gatto does not follow")], Tone.Warn, indent)
            : RepoLine.Of(a.Text + " answered with a redirect, which gatto does not follow", Tone.Warn, indent),
    };

    //the count of entries left out, and under it each one by its name or position and the rule it broke
    internal static IEnumerable<RepoLine> NotReadLines(IndexRead index, int indent)
    {
        if (index.NotRead.Count == 0) yield break;
        yield return RepoLine.Of(index.NotRead.Count == 1 ? "1 entry not read" : $"{index.NotRead.Count} entries not read", Tone.Warn, indent);
        foreach (var n in index.NotRead)
            yield return new RepoLine([new Part(n.Which, PartKind.Name), new Part("  " + n.Rule)], Tone.Dim, indent + 1);
    }
}

//one GET of a repository's file under a byte cap, the client's call or a test's stand-in
public delegate Task<FetchOutcome> Fetch(Uri uri, long cap, CancellationToken ct);

//why an index was not read: not at all, at the fetch, in its parse, or because the user stopped it
public enum IndexMiss { None, Fetch, Index, Stopped }
