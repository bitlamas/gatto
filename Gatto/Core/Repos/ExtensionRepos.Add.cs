using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Home;

namespace Gatto.Core.Repos;

//add: a name resolved over every added repository, or the shipped file of that name, written once and never over a file that is there
public static partial class ExtensionRepos
{
    public const string NextLaunch = "on at the next launch";
    public const string NotWritten = ".installed.json was not written";
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromMinutes(10);
    private static readonly Regex Leftover = new(@"\A\.(add-[0-9a-f]{8}|installed\.json\.[0-9a-f]{32})\.tmp\z");

    public static async Task<RepoResult> Add(string home, string typed, Fetch fetch, Func<string, string?> shipped, int hostApi,
        bool sessionVariable, bool stdinRedirected, Action<RepoLine> say, CancellationToken ct)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return RepoResult.Refusal;
        if (!TryName(typed, out var from, out var name)) return Failed(NotAName(typed));
        var dir = Path.Combine(home, "extensions");
        Sweep(dir);
        //a name gatto ships is gatto's before any repository's, and a repository's of that name is reached by its qualified form
        if (from is null && shipped(name) is { } text)
        {
            if (Held(dir, name) is { } held) return Failed(AlreadyIn(held));
            if (Put(dir, name, Encoding.UTF8.GetBytes(text), replace: false) is { } notPut) return Failed(notPut);
            var said = new List<RepoLine> { InstalledRow(name, null, shippedFile: true) };
            ClearOff(home, name, said);
            return new(said.Any(l => l.Tone == Tone.Warn) ? RepoOutcome.Failed : RepoOutcome.Done, said);
        }

        var added = ReadAdded(home);
        RepoAddress a;
        IndexEntry entry;
        if (from is null)
        {
            if (added.Count == 0) return Failed(RepoLine.Of(NoneAdded, Tone.Dim), new RepoLine([new Part(AddForm, PartKind.Command)], Tone.Dim));
            var offers = new List<(RepoAddress A, IndexEntry E)>();
            var misses = new List<RepoLine>();
            foreach (var t in added)
            {
                RepoAddress.TryParseShort(t, out var each);
                var (index, failure, why) = await ReadIndexAsync(each, fetch, ct).ConfigureAwait(false);
                if (why == IndexMiss.Stopped) return Failed([.. misses, .. failure]);
                if (index is null) { misses.AddRange(Named(each, failure, why)); continue; }
                if (index.Entries.FirstOrDefault(e => e.Name == name) is { } offered) offers.Add((each, offered));
            }
            //a repository that did not answer may hold the same name, so nothing installs until each one answered
            if (misses.Count > 0) return Failed([.. misses]);
            if (offers.Count == 0) return Failed(new RepoLine([new Part("no repository offers "), new Part(name, PartKind.Subject)], Tone.Dim));
            if (offers.Count > 1)
                return Failed([new RepoLine([new Part("no repository offers "), new Part(name, PartKind.Subject), new Part(" on its own")], Tone.Dim),
                    .. offers.Select(o => new RepoLine([new Part(o.A.Qualify(name), PartKind.Qualified)], Tone.Dim))]);
            (a, entry) = offers[0];
        }
        else
        {
            a = from;
            if (!added.Contains(a.Text)) return Failed(RepoLine.Of(a.Text + " is not added"));
            var (index, failure, why) = await ReadIndexAsync(a, fetch, ct).ConfigureAwait(false);
            if (index is null) return Failed([.. Named(a, failure, why)]);
            if (index.Entries.FirstOrDefault(e => e.Name == name) is not { } offered)
                return Failed(new RepoLine([new Part(a.Text + " does not offer "), new Part(name, PartKind.Subject)], Tone.Dim));
            entry = offered;
        }

        if (Held(dir, name) is { } onDisk) return Failed(AlreadyIn(onDisk));
        SayFetch(a, name, dir, say);
        var (bytes, miss) = await GetFile(a, name, fetch, ct).ConfigureAwait(false);
        if (bytes is null) return Failed([.. miss]);
        var sha = Sha(bytes);
        if (!string.Equals(sha, entry.Sha256, StringComparison.OrdinalIgnoreCase)) return Failed([.. Mismatch(name, entry.Sha256, sha)]);
        if (Put(dir, name, bytes, replace: false) is { } failedMove) return Failed(failedMove);

        var lines = new List<RepoLine> { InstalledRow(name, entry.Licence, shippedFile: false) };
        if (entry.Api > hostApi) lines.Add(NeedsApi(name, entry.Api, hostApi));
        if (!Record(home, r => r[name] = new Installed(a.Text, sha))) lines.Add(RepoLine.Of(NotWritten, Tone.Warn));
        ClearOff(home, name, lines);
        return new(lines.Any(l => l.Tone == Tone.Warn) ? RepoOutcome.Failed : RepoOutcome.Done, lines);
    }

    //a plain name, or owner/repo/name with the repository in lower case, anything else is no name and fetches nothing
    internal static bool TryName(string typed, out RepoAddress? from, out string name)
    {
        from = null;
        name = typed;
        var parts = typed.Split('/');
        if (parts.Length == 1) return RepoIndex.IsName(typed);
        if (parts.Length != 3 || !RepoAddress.TryParseShort(typed[..typed.LastIndexOf('/')], out var a) || !RepoIndex.IsName(parts[2])) return false;
        (from, name) = (a, parts[2]);
        return true;
    }

    internal static RepoLine NotAName(string typed) => new([new Part(typed, PartKind.Name), new Part(" is not an extension name")], Tone.Warn);

    private static RepoLine AlreadyIn(string held) => RepoLine.Of(held + " is already in extensions", Tone.Warn);

    private static RepoResult Failed(params RepoLine[] lines) => new(RepoOutcome.Failed, lines);

    //an index that did not read goes under its repository's heading, a fetch row already names it
    private static IEnumerable<RepoLine> Named(RepoAddress a, IReadOnlyList<RepoLine> failure, IndexMiss why) =>
        why == IndexMiss.Index ? [RepoLine.Of(a.Text), .. failure.Select(f => f with { Indent = 1 })] : failure;

    private static RepoLine InstalledRow(string name, string? licence, bool shippedFile) =>
        new(shippedFile
            ? [new Part("installed "), new Part(name, PartKind.Subject), new Part(", " + NextLaunch)]
            : [new Part("installed "), new Part(name, PartKind.Subject), new Part(", "), new Part(licence ?? "", PartKind.Licence), new Part(", " + NextLaunch)]);

    private static RepoLine NeedsApi(string name, int api, int hostApi) => RepoLine.Of($"{name} needs api {api}, this gatto has {hostApi}");

    //the two hashes and the sentence under them, each hash whole in the row so the face decides how much of it fits
    private static IEnumerable<RepoLine> Mismatch(string name, string index, string file) =>
        [new([new Part(name + ".csx"), new Part(": sha256 "), new Part(index, PartKind.Sha), new Part(", file "),
            new Part(file, PartKind.Sha)], Tone.Warn),
         RepoLine.Of("the index and the file do not match", Tone.Warn)];

    internal static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    //the file or folder of this name in the folder, letter case ignored, as the disk spells it, null when there is none
    internal static string? Held(string dir, string name)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var f in Directory.EnumerateFiles(dir))
            if (string.Equals(Path.GetFileName(f), name + ".csx", StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(f);
        foreach (var d in Directory.EnumerateDirectories(dir))
            if (string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(d);
        return null;
    }

    //the address a file comes from and the place it goes, said before the GET so a slow answer shows what it waits on
    private static void SayFetch(RepoAddress a, string name, string dir, Action<RepoLine> say)
    {
        say(new([new Part(a.Raw(name + ".csx").ToString(), PartKind.Url)], Tone.Dim));
        say(new([new Part(Path.Combine(dir, name + ".csx"), PartKind.Destination)], Tone.Dim));
    }

    //the file's bytes or the row that says why there are none
    private static async Task<(byte[]? Bytes, IReadOnlyList<RepoLine> Miss)> GetFile(RepoAddress a, string name, Fetch fetch, CancellationToken ct)
    {
        FetchOutcome got;
        try { got = await fetch(a.Raw(name + ".csx"), RepoClient.FileCap, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (null, [RepoLine.Of(a.Text + " not read, stopped", Tone.Warn)]); }
        if (Miss(got, a, name + ".csx is larger than gatto reads") is { } why) return (null, [why]);
        return (got.Bytes!, []);
    }

    //the bytes under a dot name that is no source, then one move: one that fails when the target is there, or one that replaces it
    private static RepoLine? Put(string dir, string name, byte[] bytes, bool replace)
    {
        var target = Path.Combine(dir, name + ".csx");
        var tmp = Path.Combine(dir, ".add-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + ".tmp");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(tmp, bytes);
            if (replace) FileRetry.Retried(() => File.Move(tmp, target, overwrite: true));
            else File.Move(tmp, target, overwrite: false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RepoLine.Of(name + ".csx could not be put in place", Tone.Warn);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }   //best effort, the sweep at a later add takes what stays
        }
    }

    //an add or a record write that a killed process left, taken only when old, so another process's write in flight stays
    private static void Sweep(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var before = DateTime.UtcNow - LeftoverAge;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            if (!Leftover.IsMatch(Path.GetFileName(f))) continue;
            try { if (File.GetLastWriteTimeUtc(f) < before) File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   //a held leftover goes at a later add
        }
    }

    //false when the record did not read or could not be written, which the caller says under its row
    private static bool Record(string home, Action<Dictionary<string, Installed>> edit)
    {
        try { return InstalledRecord.Write(home, edit); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    //the name out of extensions_off on disk when gatto.json holds it, since the user asked for it to load
    private static void ClearOff(string home, string name, List<RepoLine> lines)
    {
        try
        {
            if (OffHolds(home, name)) GattoConfigWriter.SetExtensionOff(home, name, off: false);
        }
        catch (Exception ex) when (ex is GattoConfigException or IOException or UnauthorizedAccessException or JsonException)
        {
            lines.Add(RepoLine.Of(ex.Message, Tone.Warn));
        }
    }

    internal static bool OffHolds(string home, string name)
    {
        var path = Path.Combine(home, "gatto.json");
        if (!File.Exists(path)) return false;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("extensions_off", out var off)
            && off.ValueKind == JsonValueKind.Array && off.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == name);
    }
}
