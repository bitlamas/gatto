using Gatto.Repl;
using Gatto.Terminal;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//the rule names the role only when it is not the home's default, and a bare /role names the running one
[Collection("e2e")]
public class RoleHeaderTests
{
    //the composer's top rule in the last frame, found by the brand word on a rule row
    private static string TopRule(RichReplHarness h) =>
        h.FinalFrame().Last(r => r.Contains("─", StringComparison.Ordinal) && r.Contains("gatto", StringComparison.Ordinal)).TrimEnd();

    //succeeds for coder and default with a marker system text, and records each name it was asked for
    private static Func<string, RoleSwitchResult> Switch(List<string> asked) => name =>
    {
        asked.Add(name);
        return name.ToLowerInvariant() is "coder" or "default"
            ? new RoleSwitchResult(true, name.ToLowerInvariant(), "test-model", "the " + name + " marker", null)
            : new RoleSwitchResult(false, "", null, null, "unknown role '" + name + "'");
    };

    [Fact]
    public async Task THE_RULE_READS_GATTO_ALONE_ON_THE_DEFAULT_ROLE()
    {
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default");
        h.Keys.Line("/quit");
        await h.RunAsync();

        Assert.EndsWith(" gatto ──", TopRule(h), StringComparison.Ordinal);
        //nothing the session ever wrote holds the long form, not only the last frame
        Assert.DoesNotContain("gatto · default ─", h.Written(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ROLE_CODER_PUTS_THE_NAME_ON_THE_RULE_AND_ROLE_DEFAULT_TAKES_IT_OFF()
    {
        var asked = new List<string>();
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Switch(asked));
        h.Keys.Line("/role coder");
        await h.RunUntilAsync(() => h.ScreenText().Contains(" gatto · coder ──", StringComparison.Ordinal));

        var back = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Switch(asked));
        back.Keys.Line("/role coder").Line("/role default").Line("/quit");
        await back.RunAsync();

        Assert.EndsWith(" gatto ──", TopRule(back), StringComparison.Ordinal);
        Assert.Equal(["coder", "coder", "default"], asked);
    }

    [Fact]
    public async Task WITH_DEFAULT_ROLE_CODER_THE_RULE_IS_QUIET_ON_CODER_AND_NAMES_DEFAULT()
    {
        var asked = new List<string>();
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "coder", switchRole: Switch(asked));
        h.Keys.Line("/role coder");
        await h.RunUntilAsync(() => h.Written().Contains("role: coder", StringComparison.Ordinal));
        Assert.EndsWith(" gatto ──", TopRule(h), StringComparison.Ordinal);

        var g = new RichReplHarness(Path.GetTempPath(), defaultRole: "coder", switchRole: Switch(asked));
        g.Keys.Line("/role coder").Line("/role default").Line("/quit");
        await g.RunAsync();
        Assert.EndsWith(" gatto · default ──", TopRule(g), StringComparison.Ordinal);
    }

    //gatto.json's casing and the file's casing may differ, and the launch resolves either, so the rule compares as the launch does
    [Fact]
    public async Task A_DEFAULT_ROLE_CASED_UNLIKE_ITS_FILE_STILL_READS_GATTO_ALONE()
    {
        var asked = new List<string>();
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "Coder", switchRole: Switch(asked));
        h.Keys.Line("/role coder").Line("/quit");
        await h.RunAsync();

        Assert.EndsWith(" gatto ──", TopRule(h), StringComparison.Ordinal);
    }

    private static readonly string[] Visor = ["  /l、", "（▀､▀ ７", "  l  ~ヽ", "  じしf_,)ノ"];

    //the switch hands down the coder file's teal and visor cat, as GattoApp does from the role file
    private static RoleSwitchResult Coder(string name) =>
        new(true, "coder", "test-model", "the coder marker", null, RoleTint: (Theme.ParseTint("#4BBECD"), null), RoleAvatar: Visor);

    [Fact]
    public async Task A_ROLE_SWITCH_PAINTS_THE_RULE_AND_THE_BANNER_IN_THE_FILES_TINT()
    {
        var tealCoder = Ansi.Fg(Theme.ParseTint("#4BBECD"), true) + "coder";

        var still = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Coder);
        still.Keys.Line("/quit");
        await still.RunAsync();
        Assert.DoesNotContain(tealCoder, still.RawWritten(), StringComparison.Ordinal);
        Assert.DoesNotContain("（▀､▀ ７", still.Written(), StringComparison.Ordinal);

        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Coder);
        h.Keys.Line("/role coder").Line("/new").Line("/quit");
        await h.RunAsync();
        Assert.Contains(tealCoder, h.RawWritten(), StringComparison.Ordinal);
        Assert.Contains("（▀､▀ ７", h.Written(), StringComparison.Ordinal);
    }

    //gatto coder is the commonest launch, and its tint and cat reach the first paint with no /role
    [Fact]
    public async Task A_LAUNCHED_ROLE_PAINTS_ITS_FILES_TINT_AND_CAT_BEFORE_ANY_SWITCH()
    {
        var tealCoder = Ansi.Fg(Theme.ParseTint("#4BBECD"), true) + "coder";

        var plain = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", roleName: "coder");
        plain.Keys.Line("/quit");
        await plain.RunAsync();
        Assert.DoesNotContain(tealCoder, plain.RawWritten(), StringComparison.Ordinal);
        Assert.DoesNotContain("（▀､▀ ７", plain.Written(), StringComparison.Ordinal);

        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", roleName: "coder",
            roleTint: (Theme.ParseTint("#4BBECD"), null), roleAvatar: Visor);
        h.Keys.Line("/quit");
        await h.RunAsync();
        Assert.Contains(tealCoder, h.RawWritten(), StringComparison.Ordinal);
        Assert.Contains("（▀､▀ ７", h.Written(), StringComparison.Ordinal);
    }

    //the cat and the word gatto take the running role's colour, even when its name is hidden
    [Theory]
    [InlineData("coder", null)]
    [InlineData(null, "coder")]
    public void THE_BANNERS_CAT_AND_WORD_TAKE_THE_RUNNING_ROLES_COLOUR(string? shown, string? running)
    {
        var told = new Theme(new TermCaps(true, true));
        var teal = Theme.ParseTint("#4BBECD");
        told.SetRoleTint("coder", teal, null);
        string Banner(string? s, string? r) => string.Join("\n",
            Gatto.Repl.Repl.BannerItem(told, s, Visor, "m", "v", GlyphSet.Unicode, r).Render(100, told, glyphs: GlyphSet.Unicode));

        Assert.Contains(told.Paint("gatto", teal, bold: true), Banner(shown, running), StringComparison.Ordinal);
        Assert.Contains(told.Paint(Visor[1], teal), Banner(shown, running), StringComparison.Ordinal);
        Assert.Contains(told.Paint("gatto", Theme.Accent, bold: true), Banner(null, "other"), StringComparison.Ordinal);
    }

    //the rich banner hides the starting seat at launch and when /new rebuilds it, and names a role switched to
    [Fact]
    public async Task THE_RICH_BANNER_HIDES_THE_STARTING_SEAT_AND_NAMES_A_SWITCHED_ROLE()
    {
        var asked = new List<string>();
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Switch(asked));
        h.Keys.Line("/new").Line("/quit");
        await h.RunAsync();
        Assert.Contains("gatto \u00b7 test-model \u00b7 ", h.Written(), StringComparison.Ordinal);
        Assert.DoesNotContain("\u00b7 default \u00b7", h.Written(), StringComparison.Ordinal);

        var c = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Switch(asked));
        c.Keys.Line("/role coder").Line("/new").Line("/quit");
        await c.RunAsync();
        Assert.Contains("gatto \u00b7 coder \u00b7 test-model \u00b7 ", c.Written(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_BARE_ROLE_PRINTS_THE_RUNNING_ROLE_AND_SWITCHES_NOTHING()
    {
        var asked = new List<string>();
        var h = new RichReplHarness(Path.GetTempPath(), defaultRole: "default", switchRole: Switch(asked));
        h.Keys.Line("/role").Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw("role: default"), h.Written());
        Assert.Empty(asked);
        Assert.Equal("sys", h.Convo.Messages[0].Content);
        Assert.Equal("test-model", h.ModelName);
    }
}
