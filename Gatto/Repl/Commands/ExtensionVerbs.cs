using Gatto.Core;
using Gatto.Core.Repos;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//the repository functions bound in Cli to the home, the client and the two terminal facts, so the REPL holds no client and reads no process
public sealed record ExtensionCommands(
    Func<CancellationToken, Task<RepoResult>> List,
    Func<RepoResult> RepoList,
    Func<string, CancellationToken, Task<RepoResult>> RepoAdd,
    Func<string, RepoResult> RepoRemove,
    Func<string?> RecordNote);   //the row the bare form adds when the install record does not read, null when it reads

//the worded forms of /extensions and gatto extensions: one parse, one usage, one refusal and one drawing of the rows for both faces and the CLI
public static class ExtensionVerbs
{
    public const string ReplCommand = "/extensions";
    public const string CliCommand = "gatto extensions";

    //two rows so neither wraps at 80 columns, the second under the first's command
    public static string[] Usage(string command) =>
        ["usage: " + command + " list", "       " + command + " repo [list | add <address> | remove <address>]"];

    //the usage with its commands inked
    public static IReadOnlyList<SystemLine> UsageRows(string command)
    {
        var usage = Usage(command);
        return [Row(usage[0], "usage: ", command + " list"), Row(usage[1], "       ", command + " repo")];

        static SystemLine Row(string text, string lead, string inked) => new(text)
        {
            Spans = [.. new SystemSpan[] { new(lead, SystemInk.Dim), new(inked, SystemInk.Command), new(text[(lead.Length + inked.Length)..], SystemInk.Dim) }
                .Where(s => s.Text.Length > 0)],
        };
    }

    public static string Refusal(string command, string verb) => command + " " + verb + " runs only at a terminal";

    public static IReadOnlyList<string> Words(string arg) => arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    //the rows a worded form answers and its outcome, every list in full, a verb this gatto lacks or a count of words off answering the usage
    public static async Task<(IReadOnlyList<string> Lines, RepoOutcome Outcome)> RunAsync(IReadOnlyList<string> words, ExtensionCommands c,
        GlyphSet g, string command, CancellationToken ct, int width = 0)
    {
        var (rows, outcome) = await RunRowsAsync(words, c, g, command, ct).ConfigureAwait(false);
        return ([.. rows.SelectMany(r => r.PlainRows(g, width))], outcome);
    }

    //the same rows with the tone each one carries, a warning in a form that failed being the failure
    public static async Task<(IReadOnlyList<SystemLine> Rows, RepoOutcome Outcome)> RunRowsAsync(IReadOnlyList<string> words, ExtensionCommands c,
        GlyphSet g, string command, CancellationToken ct)
    {
        (string Verb, Func<Task<RepoResult>> Run)? pick = words switch
        {
            ["list"] => ("list", () => c.List(ct)),
            ["repo", "list"] => ("repo list", () => Task.FromResult(c.RepoList())),
            ["repo", "add", var typed] => ("repo add", () => c.RepoAdd(typed, ct)),
            ["repo", "remove", var typed] => ("repo remove", () => Task.FromResult(c.RepoRemove(typed))),
            _ => null,
        };
        if (pick is not { } p) return (UsageRows(command), RepoOutcome.Usage);
        RepoResult r;
        try { r = await p.Run().ConfigureAwait(false); }
        catch (GattoConfigException ex) { return ([new(ex.Message, SystemTone.Fail)], RepoOutcome.Usage); }
        if (r.Outcome == RepoOutcome.Refused) return ([new(Refusal(command, p.Verb), SystemTone.Warn)], RepoOutcome.Refused);
        return ([.. Lines(r.Lines, g, command).Zip(r.Lines, (text, l) => new SystemLine(text, l.Tone switch
        {
            Tone.Dim => SystemTone.Dim,
            Tone.Warn => r.Outcome == RepoOutcome.Failed ? SystemTone.Fail : SystemTone.Warn,
            _ => SystemTone.Plain,
        }) { Spans = Spans(l, text, g, command), List = List(l, g) })], r.Outcome);
    }

    //each row as text: two cells a level, every part a repository wrote cut by its kind, a command named with the face's own
    public static IReadOnlyList<string> Lines(IReadOnlyList<RepoLine> rows, GlyphSet g, string command) =>
        [.. rows.Select(l => (new string(' ', 2 * l.Indent) + string.Concat(l.Parts.Select(p => Part(p, g, command)))).TrimEnd())];

    //the pieces of a row that has more than one ink, null for a row of one
    private static IReadOnlyList<SystemSpan>? Spans(RepoLine l, string text, GlyphSet g, string command)
    {
        if (!l.Parts.Any(p => p.Kind is PartKind.Repo or PartKind.Aside or PartKind.Command)) return null;
        var left = text.Length;
        var spans = new List<SystemSpan>();
        foreach (var span in l.Parts.Select(p => new SystemSpan(Part(p, g, command), p.Kind switch
        {
            PartKind.Repo => SystemInk.Bright,
            PartKind.Aside => SystemInk.Dim,
            PartKind.Command => SystemInk.Command,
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
        PartKind.Name => RepoText.Name(p.Text, g),
        PartKind.Description => RepoText.Description(p.Text, g),
        PartKind.Licence => RepoText.Licence(p.Text, g),
        PartKind.Format => RepoText.Format(p.Text, g),
        PartKind.Host => RepoText.Name(p.Text, g),
        PartKind.Command => command + " " + p.Text,
        _ => p.Text,
    };
}
