using Gatto.Core.Home;
using Gatto.Extensions;
using Gatto.Terminal;

namespace Gatto.Cli;

//what a launch decides for each source before any runs: an origin vouches for it, or the user is asked for a yes at its bytes
internal static class ExtensionAcceptance
{
    internal enum Answer { Load, TurnOff, Later }

    //what the load reads: whether a source may run now, and the names a no turned off at this launch
    internal sealed record Resolved(Func<ExtensionSource, bool> Accepts, IReadOnlyList<string> TurnedOff);

    internal const string No = "No, turn it off";
    internal const string Yes = "Yes, load it";
    internal const string Footer = "Esc to leave it unloaded this launch";

    //the question's rows in their order, No first, so an Enter on the default never arms a tool
    internal static readonly string[] Options = [No, Yes];

    //the answer a chosen row stands for by its place in Options. null is Esc, and a place the rows do not hold reads as Esc too
    internal static Answer Of(int? index) => index switch
    {
        0 => Answer.TurnOff,
        1 => Answer.Load,
        _ => Answer.Later,
    };

    //the file or the folder as the home holds it, sanitized since the name is a file's
    private static string Shown(ExtensionSource src) => TermText.Sanitize(
        string.Equals(Path.GetFileName(src.EntryPath), src.Name + ".csx", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine("extensions", src.Name + ".csx")
            : Path.Combine("extensions", src.Name) + Path.DirectorySeparatorChar);

    internal static string Question(ExtensionSource src, bool changed) =>
        changed ? $"{Shown(src)} changed since your yes. Load it?" : $"{Shown(src)} has no yes on record. Load it?";

    internal static string Skipped(string name) => TermText.Sanitize($"extension '{name}': no yes on record, not loaded");

    internal static string NotRecorded(string name, string why) => TermText.Sanitize($"extension '{name}': loaded for this launch only, the yes was not recorded ({why})");

    internal static string OffNotRecorded(string name, string why) => TermText.Sanitize($"extension '{name}': {why}");

    //a null asker is a launch with nobody to ask, which skips with one line each and writes nothing. off wins: an off source is never judged
    public static Resolved Resolve(string home, IReadOnlySet<string> off, Func<ExtensionSource, bool, Answer>? ask, Action<string> say)
    {
        var dir = Path.Combine(home, "extensions");
        var facts = OriginFacts.At(home, ShippedExtensions.VettedContentHashes);
        var judged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var turnedOff = new List<string>();
        var named = false;
        foreach (var src in ExtensionDiscovery.Discover(dir))
        {
            if (off.Contains(src.Name) || ExtensionHost.HashOrNull(src) is not { } hash) continue;
            if (facts.Accepts(src.Name, hash, src, dir))
            {
                judged[src.EntryPath] = hash;
                continue;
            }
            if (facts.Accepted.Unreadable && !named)
            {
                say(AcceptedRecord.NotRead);
                named = true;
            }
            if (ask is null)
            {
                say(Skipped(src.Name));
                continue;
            }
            switch (ask(src, facts.Accepted.Names(src.Name)))
            {
                case Answer.Load:
                    judged[src.EntryPath] = hash;
                    try { AcceptedRecord.Accept(home, src.Name, hash); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { say(NotRecorded(src.Name, ex.Message)); }
                    break;
                case Answer.TurnOff:
                    turnedOff.Add(src.Name);
                    try { GattoConfigWriter.SetExtensionOff(home, src.Name, off: true); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { say(OffNotRecorded(src.Name, ex.Message)); }
                    break;
            }
        }
        //the bytes are read again at the load, so a file that changed after its answer is not run on that answer
        return new(src => judged.TryGetValue(src.EntryPath, out var at) && ExtensionHost.HashOrNull(src) == at, turnedOff);
    }
}
