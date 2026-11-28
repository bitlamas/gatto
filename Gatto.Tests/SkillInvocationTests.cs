using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Session;
using Gatto.Core.Skills;

namespace Gatto.Tests;

//the message a skill invoked by name sends, the row it draws, what a compaction keeps and the record's field
public class SkillInvocationTests
{
    private static Skill S(string body) =>
        new("deploy", "ship it", body, @"C:\h\skills\deploy\SKILL.md", @"C:\h\skills\deploy", SkillPlace.Home, DateTime.UnixEpoch, [], false);

    private const string Head = @"instructions to follow for deploy, from C:\h\skills\deploy\SKILL.md. the files they name are in that file's folder.";

    [Fact]
    public void WITH_NO_ARGUMENT_THE_MESSAGE_IS_THE_HEAD_AND_THE_BODY() =>
        Assert.Equal(Head + "\n\n1. build\n2. publish", SkillInvocation.Message(S("1. build\n2. publish\n"), ""));

    [Fact]
    public void AN_ARGUMENT_GOES_ON_A_LAST_LINE_OF_ITS_OWN() =>
        Assert.Equal(Head + "\n\n1. build\n\nargument the user typed: the staging site", SkillInvocation.Message(S("1. build"), "  the staging site "));

    [Fact]
    public void ARGUMENTS_IN_THE_BODY_TAKE_THE_ARGUMENT_AND_NO_LAST_LINE_FOLLOWS()
    {
        var message = SkillInvocation.Message(S("build $ARGUMENTS, then check $ARGUMENTS"), "staging");

        Assert.Equal(Head + "\n\nbuild staging, then check staging", message);
        Assert.DoesNotContain("argument the user typed", message, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_ROW_IS_THE_LINE_AS_TYPED()
    {
        Assert.Equal("/deploy", SkillInvocation.Row(SkillInvocation.Mark(S("b"), "  ")));
        Assert.Equal("/deploy the staging site", SkillInvocation.Row(SkillInvocation.Mark(S("b"), " the staging site ")));
    }

    [Fact]
    public void THE_RECORD_CARRIES_SKILL_AND_NO_BY_AND_ROUND_TRIPS()
    {
        var convo = new Conversation("sys");
        var record = convo.UserRecord(SkillInvocation.Message(S("b"), "x"), skill: SkillInvocation.Mark(S("b"), "x"));

        var line = SessionStore.ChatJson(record);
        using var doc = JsonDocument.Parse(line);
        Assert.False(doc.RootElement.TryGetProperty("by", out _));
        Assert.Equal(new SkillMark("deploy", @"C:\h\skills\deploy\SKILL.md", "x"), SessionStore.ParseChatElement(doc.RootElement).Skill);
        Assert.DoesNotContain("\"argument\"", SessionStore.ChatJson(convo.UserRecord("y", skill: SkillInvocation.Mark(S("b"), ""))), StringComparison.Ordinal);
        Assert.DoesNotContain("\"skill\"", SessionStore.ChatJson(new ChatMessage("user", "typed")), StringComparison.Ordinal);
    }

    //a rebuilt session draws the typed line where the skill ran, and the body it sent stays out of sight
    [Fact]
    public void A_REPLAY_DRAWS_THE_TYPED_LINE_AND_NOT_THE_BODY()
    {
        var theme = new Gatto.Terminal.Theme(new Gatto.Terminal.TermCaps(true, true));
        var convo = new Conversation("sys");
        convo.Load([convo.UserRecord(SkillInvocation.Message(S("PLANTED BODY 3f1a"), "x"), skill: SkillInvocation.Mark(S("b"), "x"))]);
        convo.AddAssistant("an answer");

        var (rebuiltConvo, rebuilt) = Gatto.Repl.Render.TranscriptStore.Rebuild(
            Gatto.Repl.Render.TranscriptStore.BuildLines(new Gatto.Repl.Render.TranscriptModel("generalist"), convo), theme, "generalist", Gatto.Terminal.GlyphSet.Unicode);
        var rows = rebuilt.Items.SelectMany(i => i.Render(100, theme, glyphs: Gatto.Terminal.GlyphSet.Unicode)).Select(Gatto.Terminal.TermText.StripAnsiForWidth).ToList();

        Assert.Contains(rows, r => r.Contains("/deploy x", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Contains("PLANTED BODY 3f1a", StringComparison.Ordinal));
        Assert.Equal("x", rebuiltConvo.Messages.Single(m => m.Role == "user").Skill!.Argument);
    }
}
