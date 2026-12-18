using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Repl.Commands;

//the extensions panel's rows, pure in their arguments so a test reads every row with no loop
internal static class ExtensionsPanel
{
    internal const string EmptyLine = "no extensions in the home";
    internal const string OnNextLaunch = "on at the next launch";
    internal const string ServesEndpoint = "serves this session's endpoint";
    internal const string Removed = "removed, off until gatto closes";
    internal const string Gone = "gone from disk, runs until gatto closes";
    internal const string Changed = "changed on disk, runs as launched until gatto closes";
    internal const string NotAccepted = "not accepted";
    internal const string AskedAtLaunch = "no yes on record, gatto asks at the next launch at a terminal";
    internal static readonly IReadOnlyList<string> Header = ["origin"];
    internal const string FootNote = "/extensions list";

    //one row per source in discovery order: on wears the tick, the origin under its heading, off and failed a word in their own ink, the names follow. no tick leaves its cells blank, so a toggle moves no column
    public static List<SelectOption> Extensions(IReadOnlyList<ExtensionView> views, GlyphSet g) =>
        [.. views.Select(v => new SelectOption(v.Name, Key: v.Name,
            Description: Names(v, g) is { Length: > 0 } names ? names : null,
            Tail: v.On && v.Loaded && !v.RemovedHere ? [new SelectRun(" "), new SelectRun(g.Ok, Theme.Ok)]
                : [new SelectRun(" "), new SelectRun(new string(' ', UnicodeWidth.Of(g.Ok)))],
            Columns: [v.Origin ?? ""],
            Mark: v.RemovedHere ? null : !v.On ? new SelectRun("off", Theme.Dim) : v.Unaccepted ? new SelectRun(NotAccepted, Theme.Warn) : Failed(v) ? new SelectRun("failed", Theme.Warn) : null))];

    //the plain face's rows, one line per source with its state word and names, sanitized since a name and a tool come from a script
    public static List<string> PlainLines(IReadOnlyList<ExtensionView> views, GlyphSet g)
    {
        if (views.Count == 0) return [EmptyLine];
        var col = views.Max(v => UnicodeWidth.Of(TermText.Sanitize(v.Name))) + 2;
        var originCol = views.Any(v => v.Origin is not null) ? views.Max(v => (v.Origin ?? "").Length) + 2 : 0;
        var stateCol = views.Max(v => State(v).Length) + 2;
        return [.. views.Select(v =>
        {
            var name = TermText.Sanitize(v.Name);
            var line = name + new string(' ', col - UnicodeWidth.Of(name)) + (originCol > 0 ? (v.Origin ?? "").PadRight(originCol) : "")
                + State(v).PadRight(stateCol);
            if (Names(v, g) is { Length: > 0 } names) line += TermText.Sanitize(names) + "  ";
            if (Sentence(v) is { } fact) line += TermText.Sanitize(fact);
            return line.TrimEnd();
        })];
    }

    //the word the panel draws as the tick or the mark, blank for a source that is on and waits for the next launch
    private static string State(ExtensionView v) =>
        v.RemovedHere ? "" : !v.On ? "off" : v.Unaccepted ? NotAccepted : Failed(v) ? "failed" : v.Loaded ? "on" : "";

    //a source that is on and did not load failed, unless it waits for the next launch, off at this one, added since or not accepted
    public static bool Failed(ExtensionView v) => v.On && !v.Loaded && !v.OffAtLaunch && !v.AddedSinceLaunch && !v.RemovedHere && !v.Unaccepted;

    //the source that serves the session's endpoint is never turned off here, and a removed one has no way back before gatto closes
    public static bool Toggles(ExtensionView v) => !v.ServesEndpoint && !v.RemovedHere;

    //the fact under the cursor row: why it failed, that it was removed, gone or changed, that on waits for the next launch, or that it carries the session
    public static string? Sentence(ExtensionView v) =>
        Failed(v) ? v.Error
        : v.RemovedHere ? Removed
        : v.GoneFromDisk ? Gone
        : v.ChangedSinceLaunch ? Changed
        : v.On && v.Unaccepted ? AskedAtLaunch
        : v.On && (v.AddedSinceLaunch || v.OffAtLaunch) ? OnNextLaunch
        : v.ServesEndpoint ? ServesEndpoint
        : null;

    //each group only when it holds a name, its word singular or plural by the count, the dot between groups
    private static string Names(ExtensionView v, GlyphSet g)
    {
        var groups = new List<string>();
        void Group(string one, IReadOnlyList<string> names)
        {
            if (names.Count > 0) groups.Add((names.Count == 1 ? one : one + "s") + " " + string.Join(", ", names));
        }
        Group("tool", v.Tools);
        Group("command", v.Commands);
        Group("endpoint", v.Endpoints);
        return string.Join($" {g.Dot} ", groups);
    }
}
