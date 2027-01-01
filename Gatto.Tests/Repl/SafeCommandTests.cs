using Gatto.Core.Loop.Permissions;
using Gatto.Tests.Fakes;

namespace Gatto.Tests.Repl;

//safe is the off half of a bare wild for this session, and always and never say what new sessions start with
[Collection("e2e")]
public class SafeCommandTests
{
    //the composer's top rule in the last frame, found by the brand word on a rule row
    private static string TopRule(RichReplHarness h) =>
        h.FinalFrame().Last(r => r.Contains("─", StringComparison.Ordinal) && r.Contains("gatto", StringComparison.Ordinal));

    [Fact]
    public async Task SAFE_TURNS_WILD_OFF_FOR_THE_SESSION_AND_THE_RULE_LOSES_THE_WORD()
    {
        var wild = new WildState { On = true };
        var h = new RichReplHarness(Path.GetTempPath(), wild: wild);
        h.Keys.Line("/safe").Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw(Gatto.Repl.Commands.CommandText.WildLine(false, null)), h.Written());
        Assert.False(wild.On);
        Assert.DoesNotContain("wild", TopRule(h), StringComparison.Ordinal);
    }

    [Fact]
    public void THE_WILD_LINES_NAME_THE_PROMPTS_ALONE()
    {
        Assert.Equal("wild mode on, permission prompts are OFF for this session  " + Gatto.Terminal.GlyphSet.Unicode.Wild,
            Gatto.Repl.Commands.CommandText.WildLine(true, Gatto.Terminal.GlyphSet.Unicode));
        Assert.Equal("wild mode off, permission prompts are back on", Gatto.Repl.Commands.CommandText.WildLine(false, null));
    }

    [Fact]
    public async Task SAFE_WHEN_WILD_IS_OFF_SAYS_SO_AND_CHANGES_NOTHING()
    {
        var wild = new WildState { On = true };
        var h = new RichReplHarness(Path.GetTempPath(), wild: wild);
        h.Keys.Line("/safe").Line("/safe").Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw("wild mode is off"), h.Written());
        Assert.False(wild.On);
    }

    //the saved row speaks of new sessions, whatever gatto.json says and whatever was saved before
    [Theory]
    [InlineData("/wild never", false, true, "off", "always")]
    [InlineData("/wild never", false, false, "off", "always")]
    [InlineData("/wild always", true, false, "on", "never")]
    public async Task ALWAYS_AND_NEVER_SAY_WHAT_THEY_SAVED(string command, bool on, bool fromHome, string start, string other)
    {
        var persisted = new List<bool>();
        var wild = new WildState { On = !on };
        var h = new RichReplHarness(Path.GetTempPath(), wild: wild, wildFromHome: fromHome, persistWild: persisted.Add);
        h.Keys.Line(command).Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw(Gatto.Repl.Commands.CommandText.WildLine(on, Gatto.Terminal.GlyphSet.Unicode)), h.Written());
        Assert.True(h.Saw($"new sessions in this project start with wild {start}, \"/wild {other}\" changes that"), h.Written());
        Assert.Equal(on, wild.On);
        Assert.Equal([on], persisted);
    }

    //a project's settings file refuses /wild always, so the row names no way back
    [Fact]
    public async Task WILD_NEVER_UNDER_A_PROJECT_VETO_OFFERS_NO_COMMAND()
    {
        var wild = new WildState { On = false, ForbiddenBy = Path.Combine(Path.GetTempPath(), ".gatto", "config.json") };
        var h = new RichReplHarness(Path.GetTempPath(), wild: wild, wildFromHome: true, persistWild: _ => { });
        h.Keys.Line("/wild never").Line("/quit");
        await h.RunAsync();

        Assert.True(h.Saw(Gatto.Repl.Commands.CommandText.WildLine(false, null)), h.Written());
        Assert.True(h.Saw("new sessions in this project start with wild off"), h.Written());
        Assert.False(h.Saw("changes that"), h.Written());
    }

    //gatto.json can start the session wild with no grant stored, and the listing says what the session is
    [Theory]
    [InlineData("/permissions")]
    [InlineData("/permissions all")]
    public async Task PERMISSIONS_SAYS_THE_SESSION_IS_WILD_UNDER_A_HOME_WIDE_TRUE(string command)
    {
        var root = Directory.CreateTempSubdirectory("gatto-safe-perm-").FullName;
        try
        {
            var store = PermissionStore.Load(root, root, out _);
            var h = new RichReplHarness(root, wild: new WildState { On = true }, wildFromHome: true, permissions: store);
            h.Keys.Line(command).Line("/quit");
            await h.RunAsync();

            Assert.True(h.Saw("wild mode: on"), h.Written());
            Assert.Null(store.Wild);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
