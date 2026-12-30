using System.Net;
using Gatto.Cli;
using Gatto.Cli.Update;

namespace Gatto.Tests;

//the guard is a negative: no consent, no request, pinned at the handler where a silent request can't hide
public class UpdateCheckTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-uc-").FullName;
    public void Dispose() { try { Directory.Delete(_home, true); } catch { } }

    private static readonly DateTimeOffset Now = new(2026, 8, 13, 12, 0, 0, TimeSpan.Zero);

    //fails the test on any request, the oracle is that it is never called (an assertion about output would miss a silent request)
    private sealed class ForbiddenHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException(
                "a request was made with no consent, and the update check never asks the network without one");
        }
    }

    [Fact]
    public void NO_CONSENT_MEANS_NO_REQUEST_and_absent_is_a_no()
    {
        //null is nobody has agreed and false is a standing no, so only true lets a request out
        Assert.False(UpdateCheck.DueForRepl(consent: null, cached: null, Now));
        Assert.False(UpdateCheck.DueForRepl(consent: false, cached: null, Now));
        Assert.True(UpdateCheck.DueForRepl(consent: true, cached: null, Now));
    }

    [Fact]
    public async Task THE_HANDLER_IS_NEVER_TOUCHED_WITHOUT_CONSENT()
    {
        //the same rule at the HTTP seam, with the gate closed the handler is never touched
        var handler = new ForbiddenHandler();
        using var http = new HttpClient(handler);

        if (UpdateCheck.DueForRepl(consent: null, cached: null, Now))
            await UpdateCheck.FetchAsync(http, Now, CancellationToken.None);

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void A_FRESH_ANSWER_IS_NOT_ASKED_AGAIN_until_a_day_has_passed()
    {
        var thisMorning = new UpdateState(Now.AddHours(-6), "v0.4.1", false);
        var lastWeek = new UpdateState(Now.AddDays(-7), "v0.4.1", false);

        Assert.False(UpdateCheck.DueForRepl(true, thisMorning, Now));
        Assert.True(UpdateCheck.DueForRepl(true, lastWeek, Now));
        //exactly a day is due, the boundary is inclusive
        Assert.True(UpdateCheck.DueForRepl(true, new UpdateState(Now - UpdateCheck.Daily, "v0.4.1", false), Now));
    }

    [Fact]
    public void A_SECURITY_RELEASE_SHOUTS_and_says_why_it_is_shouting()
    {
        //the security marker comes from the release name, so recognising it costs no extra request
        var state = UpdateCheck.Parse(
            """{"tag_name":"v0.4.2","name":"v0.4.2 [security] — prompt-injection fix"}""", Now)!;

        Assert.True(state.Security);
        var line = UpdateCheck.Line(state, "0.4.0", installed: false)!;
        Assert.Contains("SECURITY", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AN_ORDINARY_RELEASE_DOES_NOT_SHOUT()
    {
        var state = UpdateCheck.Parse("""{"tag_name":"v0.4.1","name":"v0.4.1 — the shelf"}""", Now)!;

        Assert.False(state.Security);
        Assert.DoesNotContain("SECURITY", UpdateCheck.Line(state, "0.4.0", installed: false)!, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_LINE_IS_SILENT_WHEN_YOU_ARE_ALREADY_ON_IT_however_the_tag_is_spelled()
    {
        //v0.4.0 and 0.4.0 are one version, so the line stays silent for a build already on it
        var state = new UpdateState(Now, "v0.4.0", false);

        Assert.Null(UpdateCheck.Line(state, "0.4.0", installed: false));
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "0.4.0", false), "0.4.0", installed: false));
        Assert.NotNull(UpdateCheck.Line(new UpdateState(Now, "v0.5.0", false), "0.4.0", installed: false));
    }

    //never advertise a release older than this build, gatto update refuses that release by name
    [Fact]
    public void THE_LINE_NEVER_ADVERTISES_A_RELEASE_OLDER_THAN_THIS_BUILD()
    {
        //a tagged but unreleased build ahead of the live release, the case a dev build hits daily
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "v0.4.0", false), "0.4.1", installed: true));
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "0.3.4", false), "0.4.1", installed: false));
        //a security marker cannot make an older release speak, it only changes how a real update is said
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "v0.4.0", true), "0.4.1", installed: true));

        //a real update must still speak, so the fix cannot be a mute button
        Assert.NotNull(UpdateCheck.Line(new UpdateState(Now, "v0.4.2", false), "0.4.1", installed: true));
    }

    //a release candidate hears of its own release and every later one, and not of one it is ahead of, as gatto update decides
    [Fact]
    public void A_RELEASE_CANDIDATE_HEARS_OF_ITS_OWN_RELEASE()
    {
        Assert.NotNull(UpdateCheck.Line(new UpdateState(Now, "v0.4.2", false), "0.4.2-rc", installed: true));
        Assert.NotNull(UpdateCheck.Line(new UpdateState(Now, "v0.4.3", false), "0.4.2-rc", installed: true));
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "v0.4.1", false), "0.4.2-rc", installed: true));
    }

    //an unreadable tag is silence, gatto update refuses to parse it too
    [Fact]
    public void AN_UNREADABLE_TAG_IS_SILENCE_BECAUSE_THE_COMMAND_CANNOT_ACT_ON_IT()
    {
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "v0.4.2-rc1", false), "0.4.1", installed: true));
        Assert.Null(UpdateCheck.Line(new UpdateState(Now, "nightly", false), "0.4.1", installed: true));
    }

    //silence has three meanings and each gets its own sentence, from the same comparison Line uses
    [Fact]
    public void SILENCE_HAS_THREE_MEANINGS_AND_SAYS_WHICH()
    {
        //both versions take the one display form, SilenceNote reads it as Line does
        Assert.Equal("this build (v0.4.1) is ahead of the latest release (v0.4.0)",
            UpdateCheck.SilenceNote("v0.4.0", "0.4.1"));

        //the build level with the release
        Assert.Equal("you're on the latest release (v0.4.1)",
            UpdateCheck.SilenceNote("v0.4.1", "0.4.1"));

        //an unreadable tag must not report latest, the note can only say the two couldn't be compared
        foreach (var latest in new[] { null, "", "nightly", "v0.4.2-rc1" })
        {
            var note = UpdateCheck.SilenceNote(latest, "0.4.1");
            Assert.Contains("couldn't compare", note, StringComparison.Ordinal);
            Assert.DoesNotContain("latest release", note, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_SHAPE_WE_DO_NOT_RECOGNISE_IS_NOT_AN_UPDATE()
    {
        //a partial parse must give null, inventing a version from it is worse than silence
        Assert.Null(UpdateCheck.Parse("not json", Now));
        Assert.Null(UpdateCheck.Parse("[]", Now));
        Assert.Null(UpdateCheck.Parse("""{"name":"no tag here"}""", Now));
        Assert.Null(UpdateCheck.Parse("""{"tag_name":""}""", Now));
        Assert.Null(UpdateCheck.Line(null, "0.4.0", installed: false));
    }

    [Fact]
    public void THE_CACHE_ROUND_TRIPS_and_an_unreadable_one_is_simply_no_answer_yet()
    {
        UpdateCheck.WriteCache(_home, new UpdateState(Now, "v0.4.1", Security: true));

        var read = UpdateCheck.ReadCache(_home)!;
        Assert.Equal("v0.4.1", read.Latest);
        Assert.True(read.Security);
        Assert.Equal(Now, read.CheckedAt);

        File.WriteAllText(Path.Combine(_home, UpdateCheck.CacheFile), "{corrupt");
        Assert.Null(UpdateCheck.ReadCache(_home));
        Assert.Null(UpdateCheck.ReadCache(Path.Combine(_home, "nope")));
    }

    [Fact]
    public void THE_CLIENT_CARRIES_NO_TIMEOUT_so_the_callers_token_is_the_deadline()
    {
        //a timeout on the client is a budget beneath the caller's token, and a linked token cannot lengthen it
        using var http = UpdateCheck.Client(TimeSpan.FromSeconds(1));

        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
    }

    [Fact]
    public async Task A_FAILING_REQUEST_IS_SILENT_because_a_courtesy_that_interrupts_is_not_one()
    {
        //the 404 is the live path today, the repo is private until release day
        using var http = new HttpClient(new StubHandler(HttpStatusCode.NotFound, ""));

        Assert.Null(await UpdateCheck.FetchAsync(http, Now, CancellationToken.None));
    }

    [Fact]
    public async Task A_SUCCESSFUL_REQUEST_IS_PARSED_and_carries_the_time_it_was_asked()
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK,
            """{"tag_name":"v0.9.0","name":"v0.9.0 — audition"}"""));

        var state = (await UpdateCheck.FetchAsync(http, Now, CancellationToken.None))!.State;

        Assert.Equal("v0.9.0", state.Latest);
        Assert.Equal(Now, state.CheckedAt);   //the answer carries the time it was asked
    }

    //the fetch returns the release, Parse is a projection of it

    private const string AssetDigest = "d44f38419fe3468ce2e1d2a5a1e555fe921f9beb4bd19991b6c4bff4b9bbf4db";

    //deliberately different from AssetDigest so a body-reading implementation can't pass by accident
    private const string BodySha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    //mirror the measured v0.4.0 payload, and build each shape rather than cutting the digest out of one string
    private static string ReleaseJson(string? digest = AssetDigest) => $$"""
        {
          "tag_name": "v0.4.0",
          "name": "gatto 0.4.0",
          "html_url": "https://github.com/bitlamas/gatto/releases/tag/v0.4.0",
          "body": "the first public release.\n\n**verify what you downloaded**\n\n    sha256  {{BodySha}}\n",
          "assets": [
            { "name": "gatto-0.4.0-win-x64.zip",
              "size": 38125967,
              "browser_download_url": "https://github.com/bitlamas/gatto/releases/download/v0.4.0/gatto-0.4.0-win-x64.zip"{{(digest is null ? "" : $", \"digest\": \"sha256:{digest}\"")}} }
          ]
        }
        """;

    [Fact]
    public void THE_RELEASE_CARRIES_ITS_ASSET_AND_DIGEST_from_the_same_payload_the_line_reads()
    {
        var r = UpdateCheck.ParseRelease(ReleaseJson(), Now)!;

        Assert.Equal("v0.4.0", r.State.Latest);
        var zip = UpdateCheck.WindowsZip(r.Assets)!;
        Assert.Equal(AssetDigest, zip.Sha256);           //the digest comes from the asset's own field
        Assert.NotEqual(BodySha, zip.Sha256);
        Assert.Equal(38125967, zip.Size);
        Assert.EndsWith("/tag/v0.4.0", r.NotesUrl);
    }

    //the fixture keeps a body with its sha256 line, so a body-reading implementation would show up here
    [Fact]
    public void AN_ABSENT_DIGEST_IS_NULL_never_read_from_anywhere_else()
    {
        var json = ReleaseJson(digest: null);
        Assert.DoesNotContain("digest", json);           //a check on the fixture json itself
        Assert.Contains(BodySha, json);                  //the body's sha stays in the fixture as the tempting other source

        Assert.Null(UpdateCheck.WindowsZip(UpdateCheck.ParseRelease(json, Now)!.Assets)!.Sha256);
    }

    //exactly one Windows zip, the same posture Parse takes toward a shape it doesn't recognise
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ZERO_OR_TWO_WINDOWS_ZIPS_IS_NOT_AN_UPDATE(int count)
    {
        var assets = Enumerable.Range(0, count)
            .Select(i => new ReleaseAsset($"gatto-0.4.{i}-win-x64.zip", "u", null, 1))
            .ToList();

        Assert.Null(UpdateCheck.WindowsZip(assets));
    }

    //the launch line reads the same payload through Parse, a projection of ParseRelease that can't disagree with it
    [Fact]
    public void THE_OLD_PARSE_IS_THE_NEW_ONE_PROJECTED()
        => Assert.Equal(UpdateCheck.ParseRelease(ReleaseJson(), Now)!.State, UpdateCheck.Parse(ReleaseJson(), Now));

    //the line knows whether gatto is installed

    //only an installed gatto is told to run gatto update, a folder run gets the releases page
    [Fact]
    public void THE_LINE_NAMES_THE_COMMAND_ONLY_FOR_AN_INSTALLED_GATTO()
    {
        var s = new UpdateState(Now, "v0.4.2", false);

        Assert.Equal("gatto v0.4.2 is available, run gatto update", UpdateCheck.Line(s, "0.4.1", installed: true));

        var notInstalled = UpdateCheck.Line(s, "0.4.1", installed: false)!;
        Assert.DoesNotContain("gatto update", notInstalled);
        Assert.Contains(UpdateCheck.ReleasesPage, notInstalled);
    }

    //two launches tell of a release, the second with the note, then it rests until the seven days are over
    [Fact]
    public void A_RELEASE_IS_SHOWN_TWICE_THEN_RESTS_and_starts_again_after_seven_days()
    {
        var s = new UpdateState(Now, "v0.4.2", false);
        var first = UpdateCheck.Turn(s, null, Now);
        Assert.Equal(new UpdateTurn(true, false, new UpdateShown("v0.4.2", 1, Now)), first);

        //a second terminal opened a minute later counts as the second launch
        var second = UpdateCheck.Turn(s, first.Keep, Now.AddMinutes(1));
        Assert.Equal(new UpdateTurn(true, true, new UpdateShown("v0.4.2", 2, Now.AddMinutes(1))), second);

        Assert.Equal(new UpdateTurn(false, false, null), UpdateCheck.Turn(s, second.Keep, Now.AddDays(6)));
        var back = second.Keep!.At + UpdateCheck.Rest;
        Assert.Equal(new UpdateTurn(true, false, new UpdateShown("v0.4.2", 1, back)), UpdateCheck.Turn(s, second.Keep, back));
    }

    [Fact]
    public void A_NEWER_RELEASE_ENDS_THE_REST_and_a_security_release_never_rests()
    {
        var rested = new UpdateShown("v0.4.2", 2, Now);
        Assert.Equal(new UpdateTurn(true, false, new UpdateShown("v0.4.3", 1, Now)),
            UpdateCheck.Turn(new UpdateState(Now, "v0.4.3", false), rested, Now));

        //shown on every launch and never counted, so it carries no note that it will rest
        Assert.Equal(new UpdateTurn(true, false, null), UpdateCheck.Turn(new UpdateState(Now, "v0.4.2", true), rested, Now));
    }

    //the daily check rewrites the file, and the count it keeps is what stops the same release being told again
    [Fact]
    public void THE_COUNT_OUTLIVES_A_FRESH_CHECK_and_a_file_without_one_starts_it_again()
    {
        UpdateCheck.WriteCache(_home, new UpdateState(Now, "v0.4.2", false));
        UpdateCheck.WriteShown(_home, new UpdateState(Now, "v0.4.2", false), new UpdateShown("v0.4.2", 2, Now));
        UpdateCheck.WriteCache(_home, new UpdateState(Now.AddDays(1), "v0.4.2", false));

        Assert.Equal(new UpdateShown("v0.4.2", 2, Now), UpdateCheck.ReadShown(_home));
        Assert.Equal(Now.AddDays(1), UpdateCheck.ReadCache(_home)!.CheckedAt);

        //the file as an older gatto writes it, which this one still reads
        File.WriteAllText(Path.Combine(_home, UpdateCheck.CacheFile), """{"checked_at":"2026-08-13T12:00:00+00:00","latest":"v0.4.2","security":false}""");
        Assert.Null(UpdateCheck.ReadShown(_home));
        Assert.Equal("v0.4.2", UpdateCheck.ReadCache(_home)!.Latest);

        //a count below one would rest the release for good, so it starts again as an unreadable one does
        foreach (var times in new[] { 0, -3 })
        {
            File.WriteAllText(Path.Combine(_home, UpdateCheck.CacheFile), $$$"""{"checked_at":"2026-08-13T12:00:00+00:00","latest":"v0.4.2","security":false,"shown":{"tag":"v0.4.2","times":{{{times}}},"at":"2026-08-13T12:00:00+00:00"}}""");
            Assert.Null(UpdateCheck.ReadShown(_home));
        }
    }

    //a launch counts only when its count runs, which the session does at the first typed line, so the line is told on two typed launches and then rests
    [Fact]
    public void ONLY_A_COUNTED_LAUNCH_SPENDS_A_SHOWING_and_the_third_typed_one_says_nothing()
    {
        var state = new UpdateState(Now, "v0.4.2", false);
        UpdateCheck.WriteCache(_home, state);
        var unseen = Launch(state, Now);
        var first = Launch(state, Now.AddMinutes(1));
        first.Count!();
        var second = Launch(state, Now.AddHours(1));
        second.Count!();
        var third = Launch(state, Now.AddHours(2));

        Assert.Equal("v0.4.2 is available, run gatto update", unseen.Notice!.Text);
        Assert.Equal(unseen.Notice, first.Notice);
        Assert.EndsWith(UpdateCheck.ReminderNote, second.Notice!.Text, StringComparison.Ordinal);
        Assert.Null(third.Notice);
        Assert.Null(third.Count);
        Assert.Null(Launch(null, Now).Notice);
        Assert.Null(Launch(new UpdateState(Now, "v0.4.0", false), Now).Notice);
        Assert.Null(Launch(state with { Security = true }, Now).Count);
    }

    private (Gatto.Core.Aside? Notice, Action? Count) Launch(UpdateState? state, DateTimeOffset at) =>
        UpdateCheck.LaunchNotice(_home, state, "0.4.0", installed: true, () => at);

    //two sessions launched before either is typed in: each typed line adds one to what the file says then, so the pair is the two showings
    [Fact]
    public void TWO_SESSIONS_TYPED_IN_ARE_TWO_SHOWINGS_whatever_each_saw_at_launch()
    {
        var state = new UpdateState(Now, "v0.4.2", false);
        UpdateCheck.WriteCache(_home, state);
        var a = Launch(state, Now);
        var b = Launch(state, Now.AddMinutes(1));
        a.Count!();
        b.Count!();

        Assert.Equal(2, UpdateCheck.ReadShown(_home)!.Times);
        Assert.Null(Launch(state, Now.AddHours(1)).Notice);
    }

    //a session left open and typed in after two others spent the showings writes nothing, so the rest stands
    [Fact]
    public void A_SESSION_LEFT_OPEN_NEVER_UNDOES_A_REST()
    {
        var state = new UpdateState(Now, "v0.4.2", false);
        UpdateCheck.WriteCache(_home, state);
        var open = Launch(state, Now);
        Launch(state, Now.AddMinutes(1)).Count!();
        Launch(state, Now.AddMinutes(2)).Count!();
        var rested = UpdateCheck.ReadShown(_home);
        open.Count!();

        Assert.Equal(2, rested!.Times);
        Assert.Equal(rested, UpdateCheck.ReadShown(_home));
    }

    //an answer written since the launch names another release, so the launch's count is for a line no longer current and writes nothing
    [Fact]
    public void A_NEWER_ANSWER_WRITTEN_SINCE_IS_NOT_WRITTEN_OVER()
    {
        var state = new UpdateState(Now, "v0.4.2", false);
        UpdateCheck.WriteCache(_home, state);
        var open = Launch(state, Now);
        var newer = new UpdateState(Now.AddDays(1), "v0.4.3", false);
        UpdateCheck.WriteCache(_home, newer);
        open.Count!();

        Assert.Equal(newer, UpdateCheck.ReadCache(_home));
        Assert.Null(UpdateCheck.ReadShown(_home));
    }

    private const string Available = "gatto v0.4.2 is available, run gatto update";

    //the banner says gatto, so the note drops the name, and each shorter wording leaves out the part a narrow window can spare first
    [Fact]
    public void THE_NOTE_HAS_THREE_WORDINGS_and_the_reminder_is_its_grey_tail()
    {
        var state = new UpdateState(Now, "v0.4.2", false);
        var first = UpdateCheck.Notice(state, Available, note: false);
        Assert.Equal("v0.4.2 is available, run gatto update", first.Text);
        Assert.Equal(first.Text, first.Short);
        Assert.Equal("v0.4.2 is available", first.Least);
        Assert.Equal("", first.Tail);
        Assert.True(first.Warn);
        Assert.False(first.Keep);

        var second = UpdateCheck.Notice(state, Available, note: true);
        Assert.Equal(second.Short + " " + UpdateCheck.ReminderNote, second.Text);
        Assert.Equal(" " + UpdateCheck.ReminderNote, second.Tail);

        var security = state with { Security = true };
        var urgent = UpdateCheck.Notice(security, UpdateCheck.Line(security, "0.4.1", installed: true)!, note: false);
        Assert.StartsWith("v0.4.2 is available and it's a SECURITY release", urgent.Text, StringComparison.Ordinal);
        Assert.Equal("v0.4.2 is a SECURITY release", urgent.Least);
        Assert.True(urgent.Keep);
    }

    private static string Plain(string row) => System.Text.RegularExpressions.Regex.Replace(row, "\x1b\\[[0-9;]*m", "");

    //the longest wording that fits goes on the banner's own row in the warning colour, the reminder dim, and a window too narrow for any leaves the row alone
    [Fact]
    public void THE_NOTE_TAKES_THE_LONGEST_WORDING_THAT_FITS()
    {
        var theme = new Gatto.Terminal.Theme(new Gatto.Terminal.TermCaps(true, true));
        var g = Gatto.Terminal.GlyphSet.Unicode;
        var banner = new Gatto.Repl.Render.CommandEchoItem(["gatto · fake · v0.4.1"], null) { Transient = true };
        var alone = banner.Render(30, theme, g);
        var note = UpdateCheck.Notice(new UpdateState(Now, "v0.4.2", false), Available, note: true);
        banner.Aside = note;

        var wide = banner.Render(100, theme, g);
        Assert.Single(wide);
        Assert.EndsWith(UpdateCheck.ReminderNote, Plain(wide[0]), StringComparison.Ordinal);
        Assert.Equal(100, Gatto.Terminal.UnicodeWidth.Of(Plain(wide[0])));
        Assert.Contains(theme.Paint(note.Short, Gatto.Terminal.Theme.Warn), wide[0], StringComparison.Ordinal);
        Assert.Contains(theme.Paint(note.Tail, Gatto.Terminal.Theme.Dim), wide[0], StringComparison.Ordinal);
        Assert.EndsWith("run gatto update", Plain(banner.Render(70, theme, g)[0]), StringComparison.Ordinal);
        Assert.EndsWith("v0.4.2 is available", Plain(banner.Render(50, theme, g)[0]), StringComparison.Ordinal);
        Assert.Equal(alone, banner.Render(30, theme, g));
        Assert.Equal(alone.Count, banner.RowWraps(30, theme, g).Count);
    }

    //a security release never goes unsaid: when no wording fits the row, it takes a row of its own under the banner until its time is up
    [Fact]
    public void A_SECURITY_NOTE_TOO_LONG_FOR_THE_ROW_TAKES_ONE_OF_ITS_OWN()
    {
        var theme = new Gatto.Terminal.Theme(new Gatto.Terminal.TermCaps(true, true));
        var g = Gatto.Terminal.GlyphSet.Unicode;
        var banner = new Gatto.Repl.Render.CommandEchoItem(["gatto · fake · v0.4.1"], null) { Transient = true };
        var alone = banner.Render(40, theme, g).Count;
        var security = new UpdateState(Now, "v0.4.2", true);
        banner.Aside = UpdateCheck.Notice(security, UpdateCheck.Line(security, "0.4.1", installed: true)!, note: false);

        //the row has the whole width, so it carries the advice too and wraps
        var drawn = banner.Render(40, theme, g);
        Assert.True(drawn.Count > alone + 2);
        Assert.Equal(drawn.Count, banner.RowWraps(40, theme, g).Count);
        Assert.Equal("", drawn[alone]);
        var said = string.Join(" ", drawn.Skip(alone + 1).Select(r => Plain(r).Trim()));
        Assert.Contains("SECURITY release", said, StringComparison.Ordinal);
        Assert.Contains("run gatto update", said, StringComparison.Ordinal);

        banner.Aside = null;
        Assert.Equal(alone, banner.Render(40, theme, g).Count);
    }

    //the launch timer takes the showing note away and puts up the next, the update's then memory's, and then finds nothing left
    [Fact]
    public void THE_TIMER_SHOWS_THE_UPDATE_THEN_MEMORY_then_nothing()
    {
        var banner = new Gatto.Repl.Render.CommandEchoItem(["gatto · fake · v0.4.1"], null);
        var divider = new Gatto.Repl.Render.CommandEchoItem(["— resumed from an earlier session —"], null);
        var memory = Gatto.Core.Memory.MemoryIndex.Aside(3, 1)!;
        divider.Aside = UpdateCheck.Notice(new UpdateState(Now, "v0.4.2", false), Available, note: false);
        Gatto.Repl.Render.CommandEchoItem? showing = divider;
        var next = new Queue<(Gatto.Repl.Render.CommandEchoItem, Gatto.Core.Aside)>();
        next.Enqueue((banner, memory));

        Assert.True(Gatto.Repl.Repl.Advance(ref showing, next));
        Assert.Null(divider.Aside);
        Assert.Same(memory, banner.Aside);
        Assert.Same(banner, showing);
        Assert.True(Gatto.Repl.Repl.Advance(ref showing, next));
        Assert.Null(banner.Aside);
        Assert.Null(showing);
        Assert.False(Gatto.Repl.Repl.Advance(ref showing, next));
    }

    //the fetch keeps the api URL, no line a person reads may show it (all four combinations)
    [Fact]
    public void NO_USER_FACING_LINE_EVER_CARRIES_AN_API_URL()
    {
        foreach (var security in new[] { false, true })
        foreach (var installed in new[] { false, true })
        {
            var line = UpdateCheck.Line(new UpdateState(Now, "v0.4.2", security), "0.4.1", installed)!;
            Assert.DoesNotContain("api.github.com", line, StringComparison.Ordinal);
        }
    }

    private sealed class StubHandler(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }
}
