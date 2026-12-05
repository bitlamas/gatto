namespace Gatto.Core.Repos;

//a part's kind: subject is the name a row is about, qualified an owner/repo/name to type, sha a hash the face may cut, url and destination a fetch's two ends
public enum PartKind { Fixed, Aside, Repo, Name, Description, Licence, Format, Host, Command, Subject, Qualified, Sha, Url, Destination }

public enum Tone { Plain, Dim, Warn }

//a piece of a row: gatto's own words, a text a repository wrote that the face cuts by its kind, or a command the face prefixes with its own name
public sealed record Part(string Text, PartKind Kind = PartKind.Fixed);

//an extension a repository offers as the list draws it, installed or not, its other marks in words
public sealed record RepoEntry(string Name, string Description, bool Installed, string Marks);

//one row an operation returns, never drawn here: the faces cut each part, ink the tone and indent by the level
public sealed record RepoLine(IReadOnlyList<Part> Parts, Tone Tone = Tone.Plain, int Indent = 0)
{
    public static RepoLine Of(string text, Tone tone = Tone.Plain, int indent = 0) => new([new Part(text)], tone, indent);

    //the extensions listed under this row, which is their repository's heading
    public IReadOnlyList<RepoEntry> Entries { get; init; } = [];

    //the row with every part as written, for a test that reads the words
    public string Raw => string.Concat(Parts.Select(p => p.Text));
}

public enum RepoOutcome { Done, Failed, Refused, Usage }

//what an operation did and the rows that say it, the outcome being what the CLI turns into its exit code
public sealed record RepoResult(RepoOutcome Outcome, IReadOnlyList<RepoLine> Lines)
{
    public static readonly RepoResult Refusal = new(RepoOutcome.Refused, []);
}
