using Gatto.Core;
using Gatto.Core.Repos;
using Gatto.Repl.Input;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//the repository functions bound in Cli to the home, the client and the two terminal facts, so the REPL holds no client and reads no process
public sealed record ExtensionCommands(
    Func<CancellationToken, Task<RepoResult>> List,
    Func<RepoResult> RepoList,
    Func<string, CancellationToken, Task<RepoResult>> RepoAdd,
    Func<string, RepoResult> RepoRemove,
    Func<string?> RecordNote)   //the row the bare form adds when the install record does not read, null when it reads
{
    public Func<string, Action<RepoLine>, CancellationToken, Task<RepoResult>>? Add { get; init; }

    public Func<string, Action<RepoLine>, Func<string, bool>, CancellationToken, Task<RepoResult>>? Update { get; init; }

    //what a remove would delete, the flag saying whether the session has talked
    public Func<string, bool, (RemovePlan? Plan, RepoResult? Answer)>? PlanRemove { get; init; }

    public Func<RemovePlan, RepoResult>? Remove { get; init; }

    public Func<IReadOnlyList<string>>? InstalledNames { get; init; }

    public Func<bool>? Refuses { get; init; }
}

//what a face lends a worded form: early rows, a question answered by index or null for Esc, whether a bare verb lists, whether the session talked
public sealed record ExtensionFace(Action<SystemLine> Say, Func<string, IReadOnlyList<string>, int?>? Ask, bool Lists, Func<bool> Talked);

//the worded forms of /extensions and gatto extensions: one parse, one usage, one refusal and one drawing of the rows for both faces and the CLI
public static class ExtensionVerbs
{
    public const string ReplCommand = "/extensions";
    public const string CliCommand = "gatto extensions";
    public const string Keep = "keep";

    //two rows so neither wraps at 80 columns, the second under the first's command
    public static string[] Usage(string command) =>
        ["usage: " + command + " [list | add <name> | update <name> | remove <name>]", "       " + command + " repo [list | add <address> | remove <address>]"];

    //the usage with its commands inked
    public static IReadOnlyList<SystemLine> UsageRows(string command)
    {
        var usage = Usage(command);
        return [Row(usage[0], "usage: ", command), Row(usage[1], "       ", command + " repo")];

        static SystemLine Row(string text, string lead, string inked) => new(text)
        {
            Spans = [.. new SystemSpan[] { new(lead, SystemInk.Dim), new(inked, SystemInk.Command), new(text[(lead.Length + inked.Length)..], SystemInk.Dim) }
                .Where(s => s.Text.Length > 0)],
        };
    }

    public static string Refusal(string command, string verb) => command + " " + verb + " runs only at a terminal";

    public static string AsksFirst(string command, string verb) => command + " " + verb + " asks first, which needs a terminal";

    public static IReadOnlyList<string> Words(string arg) => arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    //the rows a worded form answers and its outcome, every list in full, a verb this gatto lacks or a count of words off answering the usage
    public static async Task<(IReadOnlyList<string> Lines, RepoOutcome Outcome)> RunAsync(IReadOnlyList<string> words, ExtensionCommands c,
        GlyphSet g, string command, CancellationToken ct, int width = 0, ExtensionFace? face = null)
    {
        var (rows, outcome) = await RunRowsAsync(words, c, g, command, ct, face).ConfigureAwait(false);
        return ([.. rows.SelectMany(r => r.PlainRows(g, width))], outcome);
    }

    //the same rows with the tone each one carries, a warning in a form that failed being the failure
    public static async Task<(IReadOnlyList<SystemLine> Rows, RepoOutcome Outcome)> RunRowsAsync(IReadOnlyList<string> words, ExtensionCommands c,
        GlyphSet g, string command, CancellationToken ct, ExtensionFace? face = null)
    {
        void Say(RepoLine l) => face?.Say(Row(l, g, command, RepoOutcome.Done));
        (string Verb, Func<Task<RepoResult>> Run)? pick = words switch
        {
            ["list"] => ("list", () => c.List(ct)),
            ["repo", "list"] => ("repo list", () => Task.FromResult(c.RepoList())),
            ["repo", "add", var typed] => ("repo add", () => c.RepoAdd(typed, ct)),
            ["repo", "remove", var typed] => ("repo remove", () => Task.FromResult(c.RepoRemove(typed))),
            ["add", var name] when c.Add is { } add => ("add", () => add(name, Say, ct)),
            ["update", var name] when c.Update is { } update => ("update", () => update(name, Say, q => Confirm(face, q, "replace"), ct)),
            ["remove", var name] when c.PlanRemove is not null => ("remove", () => Task.FromResult(Remove(name, c, face, Say))),
            ["add" or "update" or "remove"] when face is { Lists: true, Ask: not null } && c.Add is not null => (words[0], () => Pick(words[0], c, face, Say, ct)),
            _ => null,
        };
        if (pick is not { } p) return (UsageRows(command), RepoOutcome.Usage);
        RepoResult r;
        try { r = await p.Run().ConfigureAwait(false); }
        catch (GattoConfigException ex) { return ([new(ex.Message, SystemTone.Fail)], RepoOutcome.Usage); }
        catch (NoQuestion) { return ([new(AsksFirst(command, p.Verb), SystemTone.Warn)], RepoOutcome.Usage); }
        if (r.Outcome == RepoOutcome.Refused) return ([new(Refusal(command, p.Verb), SystemTone.Warn)], RepoOutcome.Refused);
        return ([.. r.Lines.Select(l => Row(l, g, command, r.Outcome))], r.Outcome);
    }

    //a face that cannot ask stops the form before anything changes, and keep is the first answer so Enter never deletes or overwrites
    private static bool Confirm(ExtensionFace? face, string question, string yes) =>
        face?.Ask is { } ask ? ask(question, [Keep, yes]) == 1 : throw new NoQuestion();

    private sealed class NoQuestion : Exception;

    //the plan first, what it deletes said under the command, then the question
    private static RepoResult Remove(string name, ExtensionCommands c, ExtensionFace? face, Action<RepoLine> say)
    {
        var (plan, answer) = c.PlanRemove!(name, face?.Talked() ?? false);
        if (plan is null) return answer!;
        if (face?.Ask is null) throw new NoQuestion();
        foreach (var l in plan.Listed) say(l);
        if (plan.Rereads) say(RepoLine.Of(Gatto.Repl.Repl.EffortRereadsLine, Tone.Dim));
        return Confirm(face, plan.Question, "remove") ? c.Remove!(plan) : new(RepoOutcome.Done, [RepoLine.Of("nothing was removed")]);
    }

    //a verb with no name: the refusal before any list, then a list of what the verb can take, and the pick runs the named form
    private static async Task<RepoResult> Pick(string verb, ExtensionCommands c, ExtensionFace face, Action<RepoLine> say, CancellationToken ct)
    {
        if (c.Refuses?.Invoke() == true) return RepoResult.Refusal;
        if (verb == "remove")
        {
            var names = c.InstalledNames?.Invoke() ?? [];
            if (names.Count == 0) return new(RepoOutcome.Done, [RepoLine.Of("no extensions in the home", Tone.Dim)]);
            return face.Ask!("remove an extension", names) is int k ? Remove(names[k], c, face, say) : new(RepoOutcome.Done, []);
        }
        var listed = await c.List(ct).ConfigureAwait(false);
        if (listed.Outcome == RepoOutcome.Refused) return listed;
        if (listed.Lines.Count > 0 && listed.Lines[0].Raw == ExtensionRepos.NoneAdded) return listed;
        var options = new List<string>();
        foreach (var heading in listed.Lines.Where(l => l.Entries.Count > 0))
        {
            if (!RepoAddress.TryParseShort(heading.Parts[0].Text, out var a)) continue;
            foreach (var e in heading.Entries)
                if (verb == "add" ? !e.Installed && !e.Marks.Contains(ExtensionRepos.OnDiskMark, StringComparison.Ordinal) : e.Marks.Contains(ExtensionRepos.ChangedMark, StringComparison.Ordinal))
                    options.Add(verb == "add" ? a.Qualify(e.Name) : e.Name);
        }
        var others = listed.Lines.Where(l => l.Entries.Count == 0).ToList();
        //the empty line is said only when every repository answered, since one that did not may hold what was asked for
        if (options.Count == 0)
            return new(listed.Outcome, listed.Outcome == RepoOutcome.Done ? [.. others, RepoLine.Of(verb == "add" ? "nothing left to add" : "nothing changed", Tone.Dim)] : others);
        foreach (var l in others) say(l);
        if (face.Ask!(verb + " an extension", options) is not int i) return new(RepoOutcome.Done, []);
        return verb == "add" ? await c.Add!(options[i], say, ct).ConfigureAwait(false)
            : await c.Update!(options[i], say, q => Confirm(face, q, "replace"), ct).ConfigureAwait(false);
    }

    //one row with its tone and inks, a warning in a form that failed drawn as the failure
    private static SystemLine Row(RepoLine l, GlyphSet g, string command, RepoOutcome outcome)
    {
        var text = Lines([l], g, command)[0];
        return new SystemLine(text, l.Tone switch
        {
            Tone.Dim => SystemTone.Dim,
            Tone.Warn => outcome == RepoOutcome.Failed ? SystemTone.Fail : SystemTone.Warn,
            _ => SystemTone.Plain,
        }) { Spans = Spans(l, text, g, command), List = List(l, g) };
    }

    //each row as text: two cells a level, every part a repository wrote cut by its kind, a command named with the face's own
    public static IReadOnlyList<string> Lines(IReadOnlyList<RepoLine> rows, GlyphSet g, string command) =>
        [.. rows.Select(l => (new string(' ', 2 * l.Indent) + string.Concat(l.Parts.Select(p => Part(p, g, command)))).TrimEnd())];

    //the pieces of a row that has more than one ink, null for a row of one
    private static IReadOnlyList<SystemSpan>? Spans(RepoLine l, string text, GlyphSet g, string command)
    {
        if (!l.Parts.Any(p => p.Kind is PartKind.Repo or PartKind.Aside or PartKind.Command or PartKind.Subject or PartKind.Qualified)) return null;
        var left = text.Length;
        var spans = new List<SystemSpan>();
        foreach (var span in l.Parts.Select(p => new SystemSpan(Part(p, g, command), p.Kind switch
        {
            PartKind.Repo or PartKind.Subject => SystemInk.Bright,
            PartKind.Aside => SystemInk.Dim,
            PartKind.Command or PartKind.Qualified => SystemInk.Command,
            _ => SystemInk.Plain,
        })).Prepend(new SystemSpan(new string(' ', 2 * l.Indent), SystemInk.Plain)))
        {
            var s = span.Text[..Math.Min(span.Text.Length, left)];
            left -= s.Length;
            if (s.Length > 0) spans.Add(span with { Text = s });
        }
        return spans;
    }

    private static SystemList? List(RepoLine l, GlyphSet g) => l.Entries.Count == 0 ? null
        : new([.. l.Entries.Select(e => new SystemListRow(e.Installed, RepoText.Name(e.Name, g), e.Marks, RepoText.Description(e.Description, g)))], "extension");

    private static string Part(Part p, GlyphSet g, string command) => p.Kind switch
    {
        PartKind.Name or PartKind.Subject => RepoText.Name(p.Text, g),
        PartKind.Description => RepoText.Description(p.Text, g),
        PartKind.Licence => RepoText.Licence(p.Text, g),
        PartKind.Format => RepoText.Format(p.Text, g),
        PartKind.Host => RepoText.Name(p.Text, g),
        PartKind.Command => command + " " + p.Text,
        PartKind.Sha => p.Text.Length > 10 ? p.Text[..5] + g.Ellipsis + p.Text[^5..] : p.Text,   //the two ends a reader holds against another hash
        PartKind.Destination => g.Right + " " + HomePath.AbbreviateProfile(p.Text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        _ => p.Text,
    };
}
