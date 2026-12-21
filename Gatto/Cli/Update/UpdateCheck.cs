using System.Text.Json;

namespace Gatto.Cli.Update;

//the cached result of the last update check, and the daily gate reads CheckedAt rather than its own clock
public sealed record UpdateState(DateTimeOffset CheckedAt, string? Latest, bool Security);

//how often the line for one release was shown and when last, so a release is announced twice and then rests
public sealed record UpdateShown(string Tag, int Times, DateTimeOffset At);

//what this launch does with the line: show it or not, with the reminder note or not, and the count to keep after
public readonly record struct UpdateTurn(bool Show, bool Note, UpdateShown? Keep);

//the digest field is the only home for this hash, don't also read the body or the .sha256 sidecar
internal sealed record ReleaseAsset(string Name, string Url, string? Sha256, long Size);

//one payload for the launch line and the updater, so the two cannot disagree about a release
internal sealed record Release(UpdateState State, IReadOnlyList<ReleaseAsset> Assets, string NotesUrl);

//no request without a yes in update_check. doctor runs anyway (the user typed it), and both timeouts must be set on the client
internal static class UpdateCheck
{
    //what gatto asks: an API endpoint, so the reply is JSON
    internal const string ReleasesUrl = "https://api.github.com/repos/bitlamas/gatto/releases/latest";

    //what a person is sent to: this one has to be a page, since the reader cannot run gatto update
    internal const string ReleasesPage = "https://github.com/bitlamas/gatto/releases/latest";
    internal const string CacheFile = "update_check.json";

    //how stale a cached answer may be before the REPL asks again. a check costs one small request, and a release is then known within a day
    internal static readonly TimeSpan Daily = TimeSpan.FromDays(1);

    //how long the line rests after its second showing before it comes back for the same release
    internal static readonly TimeSpan Rest = TimeSpan.FromDays(7);

    //the grey words after the line's second showing, which say when it comes back, from the rest gatto keeps
    internal static string ReminderNote => $"(next reminder in {Rest.Days} days)";

    //a release whose name holds this marker is a security release, and both the release script and the reader cite this one definition
    internal const string SecurityMarker = "[security]";

    //due when the user agreed and there is no cached answer or the cached one is older than Daily
    public static bool DueForRepl(bool? consent, UpdateState? cached, DateTimeOffset now) =>
        consent == true && (cached is null || now - cached.CheckedAt >= Daily);

    //the REPL's start line, or null when there is nothing worth saying. display only so it never enters a prompt, and installed takes no default
    public static string? Line(UpdateState? state, string running, bool installed)
    {
        if (state?.Latest is not { Length: > 0 } latest) return null;

        //by the same comparison UpdateCommand makes, so the line and the command agree. an unreadable tag stays silent for the same reason
        if (!ReleaseVersion.TryParse(latest, out var theirs)
            || !ReleaseVersion.TryParseRunning(running, out var mine, out var prerelease)
            || !theirs.Replaces(mine, prerelease)) return null;

        //installed gatto gets the command and a folder copy gets the page, since gatto update refuses when it isn't installed
        var next = installed ? "run gatto update" : $"see what changed: {ReleasesPage}";

        return state.Security
            //a security release says so, since a reader who sees that word acts differently from one who reads "update available"
            ? $"gatto {ReleaseVersion.WithV(latest)} is available and it's a SECURITY release, {next}"
            : $"gatto {ReleaseVersion.WithV(latest)} is available, {next}";
    }

    //a release is shown on two launches, the second with the note, then rests for Rest and starts again. a security release shows on every launch and is never counted
    public static UpdateTurn Turn(UpdateState state, UpdateShown? shown, DateTimeOffset now)
    {
        if (state.Security || state.Latest is not { Length: > 0 } latest) return new(true, false, null);
        if (shown is null || shown.Tag != latest || (shown.Times >= 2 && now - shown.At >= Rest))
            return new(true, false, new(latest, 1, now));
        return shown.Times == 1 ? new(true, true, new(latest, 2, now)) : new(false, false, null);
    }

    //the note at the banner's right edge, in the warning colour. the banner already says gatto, so the line drops the name
    public static Gatto.Core.Aside Notice(UpdateState state, string line, bool note)
    {
        var body = line.StartsWith("gatto ", StringComparison.Ordinal) ? line["gatto ".Length..] : line;
        var tag = ReleaseVersion.WithV(state.Latest ?? "");
        //the reminder goes first in a narrow window, then the advice, and a security release keeps its word to the last
        return new(note ? body + " " + ReminderNote : body, body)
        {
            Least = state.Security ? $"{tag} is a SECURITY release" : $"{tag} is available",
            Warn = true,
            Tail = note ? " " + ReminderNote : "",
            Keep = state.Security,
        };
    }

    //this launch's note, or null, and what counts it, which the session runs once a person types, so a launch nobody typed into is not counted
    public static (Gatto.Core.Aside? Notice, Action? Count) LaunchNotice(string home, UpdateState? cached, string running, bool installed, Func<DateTimeOffset> clock)
    {
        //installed is computed from the same install read gatto update makes, so the advice is something the user can act on
        if (cached is null || Line(cached, running, installed) is not { } line) return (null, null);
        var turn = Turn(cached, ReadShown(home), clock());
        if (!turn.Show) return (null, null);
        return (Notice(cached, line, turn.Note), turn.Keep is { Tag: var tag } ? () => CountShowing(home, tag, clock()) : null);
    }

    //adds one showing to what the file says when the person types, so a session left open never undoes a rest or writes over a newer answer
    public static void CountShowing(string home, string tag, DateTimeOffset now)
    {
        if (ReadCache(home) is not { } state || state.Latest != tag) return;
        if (Turn(state, ReadShown(home), now).Keep is { } keep) Write(home, state, keep);
    }

    //what to say when Line is silent, using the same comparison so the two surfaces can't disagree. an unreadable tag is never the latest release
    public static string SilenceNote(string? latest, string running)
    {
        if (latest is not { Length: > 0 })
            return $"couldn't compare this build ({ReleaseVersion.WithV(running)}) with GitHub's answer";

        if (!ReleaseVersion.TryParse(latest, out var theirs) || !ReleaseVersion.TryParseRunning(running, out var mine))
            return $"couldn't compare this build ({ReleaseVersion.WithV(running)}) with the tag GitHub reported ({ReleaseVersion.WithV(latest)})";

        return mine.IsNewerThan(theirs)
            ? $"this build ({ReleaseVersion.WithV(running)}) is ahead of the latest release ({ReleaseVersion.WithV(latest)})"
            : $"you're on the latest release ({ReleaseVersion.WithV(running)})";
    }

    //a projection of ParseRelease, so the launch line and the update command never read one payload two ways. null on anything unexpected, a shape we don't recognise is not an update
    public static UpdateState? Parse(string json, DateTimeOffset now) => ParseRelease(json, now)?.State;

    //everything the launch line and the update command need from one payload, or null on anything unexpected
    public static Release? ParseRelease(string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;

            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? "" : "";

            //html_url is always there, but this fallback is a URL a person reads, so it points at the page
            var notes = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
                ? h.GetString() ?? ReleasesPage : ReleasesPage;

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var an = a.TryGetProperty("name", out var x) && x.ValueKind == JsonValueKind.String
                        ? x.GetString() : null;
                    var url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String
                        ? u.GetString() : null;
                    if (an is not { Length: > 0 } || url is not { Length: > 0 }) continue;

                    var size = a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number
                        && s.TryGetInt64(out var bytes) ? bytes : 0L;

                    var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString() : null;
                    assets.Add(new ReleaseAsset(an, url, Sha256Of(digest), size));
                }

            return new Release(
                new UpdateState(now, tag, name.Contains(SecurityMarker, StringComparison.OrdinalIgnoreCase)),
                assets, notes);
        }
        catch (JsonException) { return null; }
    }

    //the 64 hex characters after sha256:, lower-cased, or null for every other shape
    private static string? Sha256Of(string? digest)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var hex = digest[prefix.Length..];
        if (hex.Length != 64) return null;
        foreach (var c in hex)
            if (!char.IsAsciiHexDigit(c)) return null;

        return hex.ToLowerInvariant();
    }

    //exactly one -win-x64.zip asset, else null (zero means nothing gatto recognises, two would be a choice)
    public static ReleaseAsset? WindowsZip(IReadOnlyList<ReleaseAsset> assets) =>
        assets.Where(a => a.Name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)).ToList()
            is [var one] ? one : null;

    //the one download this system runs, named as the Windows one is
    public static ReleaseAsset? Download(IReadOnlyList<ReleaseAsset> assets)
    {
        if (!OperatingSystem.IsLinux()) return WindowsZip(assets);
        var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        return assets.Where(a => a.Name.EndsWith(arm ? "-linux-arm64.tar.gz" : "-linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase)).ToList()
            is [var one] ? one : null;
    }

    public static UpdateState? ReadCache(string home)
    {
        try
        {
            var path = Path.Combine(home, CacheFile);
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            return new UpdateState(
                DateTimeOffset.TryParse(r.GetProperty("checked_at").GetString(), out var at) ? at : default,
                r.TryGetProperty("latest", out var l) ? l.GetString() : null,
                r.TryGetProperty("security", out var s) && s.ValueKind == JsonValueKind.True);
        }
        catch (Exception) { return null; }   //an unreadable cache is simply no answer yet
    }

    //the count kept beside the answer, or null when there is none or it cannot be read
    public static UpdateShown? ReadShown(string home)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, CacheFile)));
            if (!doc.RootElement.TryGetProperty("shown", out var s) || s.ValueKind != JsonValueKind.Object) return null;
            //a count below one, from a damaged write or a hand, would silence the release for good, so it starts again like an unreadable one
            return s.GetProperty("tag").GetString() is { Length: > 0 } tag && DateTimeOffset.TryParse(s.GetProperty("at").GetString(), out var at)
                && s.GetProperty("times").GetInt32() is var times and >= 1
                ? new UpdateShown(tag, times, at) : null;
        }
        catch (Exception) { return null; }   //a count that cannot be read starts again, which shows the line once more
    }

    //a fresh answer keeps the count already there, since a check a day must not announce the same release again
    public static void WriteCache(string home, UpdateState state) => Write(home, state, ReadShown(home));

    //the count after a launch showed the line, beside the answer it was shown for, which the caller already holds
    public static void WriteShown(string home, UpdateState state, UpdateShown shown) => Write(home, state, shown);

    private static void Write(string home, UpdateState state, UpdateShown? shown)
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                checked_at = state.CheckedAt.ToString("o"),
                latest = state.Latest,
                security = state.Security,
                shown = shown is null ? null : new { tag = shown.Tag, times = shown.Times, at = shown.At.ToString("o") },
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(home, CacheFile), json);
        }
        catch (Exception) { } //a cache we cannot write costs one extra check tomorrow
    }

    //only the connect is bounded here, the whole exchange is the caller's token, since a timed client caps any deadline above it
    public static HttpClient Client(TimeSpan connect) =>
        new(new SocketsHttpHandler { ConnectTimeout = connect }) { Timeout = Timeout.InfiniteTimeSpan };

    //silent on every failure, a courtesy that interrupts a launch to report itself has stopped being one
    public static Task<Release?> FetchAsync(HttpClient http, DateTimeOffset now, CancellationToken ct) =>
        FetchAsync(http, ReleasesUrl, now, ct);

    //one request shape and one parser for any repo's release, a copy could lose the user agent GitHub refuses
    public static async Task<Release?> FetchAsync(
        HttpClient http, string url, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            //a request with no user agent is refused, and naming ourselves is the honest thing to send
            req.Headers.TryAddWithoutValidation("User-Agent", "gatto/" + Gatto.Core.GattoVersion.String);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;   //any non-success status gives null, a 404 while the repo is private is expected
            return ParseRelease(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false), now);
        }
        catch (Exception) { return null; }
    }
}
