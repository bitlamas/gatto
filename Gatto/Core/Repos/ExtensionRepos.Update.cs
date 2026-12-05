namespace Gatto.Core.Repos;

//update: an installed file against its own repository's index, never the record alone, and an edit asked about before anything is fetched
public static partial class ExtensionRepos
{
    public static async Task<RepoResult> Update(string home, string name, Fetch fetch, int hostApi, bool sessionVariable, bool stdinRedirected,
        Action<RepoLine> say, Func<string, bool> replaceEdited, CancellationToken ct)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return RepoResult.Refusal;
        if (!RepoIndex.IsName(name)) return Failed(NotAName(name));
        var read = InstalledRecord.Read(home);
        if (read.Unreadable) return Failed(RepoLine.Of(InstalledRecord.NotRead, Tone.Warn));
        var dir = Path.Combine(home, "extensions");
        var held = Held(dir, name);
        if (held is not null && Directory.Exists(Path.Combine(dir, held))) return Failed(RepoLine.Of(held + " is a folder in extensions", Tone.Warn));
        if (read.Of(name) is not { } rec)
            return Failed(RepoLine.Of(held is null ? name + " is not installed" : name + " was not installed from a repository"));
        if (held is null)
        {
            Record(home, r => r.Remove(name));
            return Failed(RepoLine.Of(name + " is not installed"));
        }

        if (!ReadAdded(home).Contains(rec.Repo)) return Failed(RepoLine.Of(rec.Repo + " is not added"));
        RepoAddress.TryParseShort(rec.Repo, out var a);
        var (index, failure, why) = await ReadIndexAsync(a, fetch, ct).ConfigureAwait(false);
        if (index is null) return Failed([.. Named(a, failure, why)]);
        if (index.Entries.FirstOrDefault(e => e.Name == name) is not { } entry)
            return Failed(new RepoLine([new Part(a.Text + " no longer offers "), new Part(name, PartKind.Subject)], Tone.Dim));
        var path = Path.Combine(dir, held);
        var onDisk = Sha(File.ReadAllBytes(path));
        if (string.Equals(onDisk, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            return new(RepoOutcome.Done, [new RepoLine([new Part(name, PartKind.Subject), new Part(" is as "), new Part(a.Text, PartKind.Repo), new Part(" has it")])]);

        //the two hashes one under the other before anything changes, the second label padded so their drawn ends line up
        SayFetch(a, name, dir, say);
        const string at = "installed at ";
        say(new([new Part(at), new Part(rec.Sha256, PartKind.Sha)], Tone.Dim));
        say(new([new Part("index has".PadRight(at.Length)), new Part(entry.Sha256, PartKind.Sha)], Tone.Dim));
        if (!string.Equals(onDisk, rec.Sha256, StringComparison.OrdinalIgnoreCase) && !replaceEdited(name + ".csx was edited. replace it?"))
            return new(RepoOutcome.Done, [RepoLine.Of("nothing was changed")]);

        var (bytes, miss) = await GetFile(a, name, fetch, ct).ConfigureAwait(false);
        if (bytes is null) return Failed([.. miss]);
        var sha = Sha(bytes);
        if (!string.Equals(sha, entry.Sha256, StringComparison.OrdinalIgnoreCase)) return Failed([.. Mismatch(name, entry.Sha256, sha)]);
        if (Put(dir, name, bytes, replace: true) is { } failedMove) return Failed(failedMove);

        //an update leaves extensions_off as it is, so the new file waits for the next launch and is never said to be on
        var lines = new List<RepoLine> { new([new Part("updated "), new Part(name, PartKind.Subject), new Part(", available at the next launch")]) };
        if (entry.Api > hostApi) lines.Add(NeedsApi(name, entry.Api, hostApi));
        if (!Record(home, r => r[name] = new Installed(a.Text, sha))) lines.Add(RepoLine.Of(NotWritten, Tone.Warn));
        return new(lines.Any(l => l.Tone == Tone.Warn) ? RepoOutcome.Failed : RepoOutcome.Done, lines);
    }
}
