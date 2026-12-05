using System.Text.Json;
using Gatto.Core.Home;
using Gatto.Core.Tools;

namespace Gatto.Core.Repos;

//what a session knows that a remove asks about: the source serving it, each loaded source's endpoints, its armed tools, whether it talked, the role files naming an endpoint
public sealed record RemoveSession(string? Serving, Func<string, IReadOnlyList<string>> EndpointsOf, Func<string, bool> HasArmedTool, bool Talked,
    Func<string, IReadOnlyList<string>> RolesNaming);

//one source on disk a remove matched: a top-level file or a folder holding the entry file, spelled as the disk spells it
public sealed record RemoveSource(string Path, string Stem);

//what a yes deletes and what the question lists, built before the question so a keep touches nothing
public sealed record RemovePlan(string Name, IReadOnlyList<RemoveSource> Sources, IReadOnlyList<string> Files, bool Recorded, bool MoveDefault,
    IReadOnlyList<RepoLine> Listed, bool Rereads)
{
    public string Question => "remove " + Name + "?";
}

//remove: any source in the folder, vetted and hand-dropped included, its script first and the rest only once the script is gone
public static partial class ExtensionRepos
{
    private const string EntryFile = "main.csx";

    public static (RemovePlan? Plan, RepoResult? Answer) PlanRemove(string home, string typed, RemoveSession? session, bool sessionVariable, bool stdinRedirected)
    {
        if (TerminalOnly.Refuses(sessionVariable, stdinRedirected)) return (null, RepoResult.Refusal);
        var dir = Path.Combine(home, "extensions");
        var sources = Sources(dir, typed);
        if (sources.Count == 0) return (null, Failed(new RepoLine([new Part(typed, PartKind.Name), new Part(" is not installed")])));
        var name = sources[0].Stem;
        var stems = sources.Select(s => s.Stem).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (session?.Serving is { } serving && stems.Contains(serving, StringComparer.OrdinalIgnoreCase))
            return (null, Failed(new RepoLine([new Part(name, PartKind.Subject), new Part(" serves this session's endpoint")], Tone.Warn)));

        var listed = new List<RepoLine>(sources.Select(s => Listed(Path.Combine("extensions", Path.GetFileName(s.Path)))));
        var files = new List<string>();
        foreach (var stem in stems)
        {
            if (Leaf(dir, stem + ".json") is { } settings) { files.Add(Path.Combine(dir, settings)); listed.Add(Listed(Path.Combine("extensions", settings))); }
            var secretsDir = Path.Combine(home, "secrets");
            if (Leaf(secretsDir, stem + ".bin") is { } secrets) { files.Add(Path.Combine(secretsDir, secrets)); listed.Add(Listed(Path.Combine("secrets", secrets))); }
        }
        var recorded = InstalledRecord.Read(home).Entries is { } entries && entries.Keys.Any(k => stems.Contains(k, StringComparer.OrdinalIgnoreCase));
        if (recorded) listed.Add(Listed("its entry in .installed.json"));

        var moveDefault = false;
        if (session is not null)
        {
            var endpoints = stems.SelectMany(session.EndpointsOf).Distinct(StringComparer.Ordinal).ToList();
            var (defaultEndpoint, hasLocal) = DefaultAndLocal(home);
            if (hasLocal && defaultEndpoint is not null && endpoints.Contains(defaultEndpoint))
            {
                moveDefault = true;
                listed.Add(Listed("default_endpoint moves to local"));
                listed.Add(Listed(LocalModel(home) is null ? "local has no model set" : "the next launch uses local"));
            }
            foreach (var endpoint in endpoints)
                foreach (var role in session.RolesNaming(endpoint))
                    listed.Add(Listed(Path.Combine("roles", role) + " names " + endpoint + ", left as it is"));
        }
        var rereads = session is { Talked: true } && stems.Any(session.HasArmedTool);
        return (new RemovePlan(name, sources, files, recorded, moveDefault, listed, rereads), null);
    }

    //the scripts first: when one does not go, nothing else is touched, and a script of the same name already deleted is said
    public static RepoResult Remove(string home, RemovePlan plan, ArmedSources? armed)
    {
        var gone = new List<RepoLine>();
        foreach (var s in plan.Sources)
        {
            var shown = Path.Combine("extensions", Path.GetFileName(s.Path));
            try
            {
                if (Directory.Exists(s.Path)) Directory.Delete(s.Path, recursive: true);
                else File.Delete(s.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Failed([.. gone, RepoLine.Of(shown + " could not be deleted", Tone.Warn)]);
            }
            gone.Add(RepoLine.Of(shown + " was deleted", Tone.Dim));
        }
        var stems = plan.Sources.Select(s => s.Stem).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var stem in stems) armed?.Remove(stem);

        var lines = new List<RepoLine> { new([new Part("removed "), new Part(plan.Name, PartKind.Subject)]) };
        if (plan.Recorded && !Record(home, r =>
            {
                foreach (var key in r.Keys.Where(k => stems.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) r.Remove(key);
            }))
            lines.Add(RepoLine.Of(NotWritten, Tone.Warn));
        //a later delete that fails is said and the others still go
        foreach (var f in plan.Files)
        {
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines.Add(RepoLine.Of(Path.Combine(Path.GetFileName(Path.GetDirectoryName(f)!), Path.GetFileName(f)) + " could not be deleted", Tone.Warn));
            }
        }
        if (plan.MoveDefault)
        {
            try { GattoConfigWriter.SetDefaultEndpoint(home, "local"); }
            catch (GattoConfigException ex) { lines.Add(RepoLine.Of(ex.Message, Tone.Warn)); }
        }
        foreach (var stem in stems) ClearOff(home, stem, lines);
        DropCached(Path.Combine(home, "extensions", ".cache"), stems);
        return new(lines.Any(l => l.Tone == Tone.Warn) ? RepoOutcome.Failed : RepoOutcome.Done, lines);
    }

    //the installed sources a remove may name with no name typed, one row per stem
    public static IReadOnlyList<string> InstalledNames(string home)
    {
        var dir = Path.Combine(home, "extensions");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*.csx").Select(Path.GetFileNameWithoutExtension)
            .Concat(Directory.EnumerateDirectories(dir).Where(d => File.Exists(Path.Combine(d, EntryFile))).Select(Path.GetFileName))
            .OfType<string>().Where(n => !n.StartsWith('.')).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    //the sources of this name, letter case ignored, and none for a name that could reach outside the folder or a dot entry
    private static List<RemoveSource> Sources(string dir, string typed)
    {
        if (typed.Length == 0 || typed.StartsWith('.') || typed.Contains("..", StringComparison.Ordinal) || typed.IndexOfAny(['/', '\\']) >= 0
            || !Directory.Exists(dir)) return [];
        var found = new List<RemoveSource>();
        foreach (var f in Directory.EnumerateFiles(dir, "*.csx"))
            if (string.Equals(Path.GetFileNameWithoutExtension(f), typed, StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith('.'))
                found.Add(new(f, Path.GetFileNameWithoutExtension(f)));
        foreach (var d in Directory.EnumerateDirectories(dir))
            if (string.Equals(Path.GetFileName(d), typed, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(d, EntryFile)))
                found.Add(new(d, Path.GetFileName(d)));
        return found;
    }

    private static RepoLine Listed(string text) => RepoLine.Of(text, Tone.Dim);

    //a file of the folder by its name, letter case ignored, as the disk spells it
    private static string? Leaf(string dir, string file) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).FirstOrDefault(f => string.Equals(f, file, StringComparison.OrdinalIgnoreCase)) : null;

    //default_endpoint and whether an endpoint called local exists, read from disk since the launch's copy may be old
    private static (string? Default, bool HasLocal) DefaultAndLocal(string home)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "gatto.json")));
            var root = doc.RootElement;
            var def = root.TryGetProperty("default_endpoint", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            var local = root.TryGetProperty("endpoints", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("local", out _);
            return (def, local);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return (null, false); }
    }

    private static string? LocalModel(string home)
    {
        try { return GattoConfig.Load(home).ModelDefaultFor("local"); }
        catch (GattoConfigException) { return null; }
    }

    //a cached DLL that a running gatto holds stays, and the sweep at a later launch takes it
    private static void DropCached(string cache, IReadOnlyList<string> stems)
    {
        if (!Directory.Exists(cache)) return;
        foreach (var f in Directory.EnumerateFiles(cache))
        {
            if (!stems.Any(s => CacheName.IsOf(Path.GetFileName(f), s))) continue;
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   //held by a live process
        }
    }
}
