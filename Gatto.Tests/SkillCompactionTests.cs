using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Session;
using Gatto.Core.Skills;

namespace Gatto.Tests;

//each of the three places a compaction keeps a last message holds a skill's name, path and argument, and no line of its body
public class SkillCompactionTests
{
    private const string Body = "PLANTED STEP 71c2\nsecond PLANTED STEP for $ARGUMENTS";

    private static Skill S(string body) =>
        new("deploy", "ship it", body, @"C:\h\skills\deploy\SKILL.md", @"C:\h\skills\deploy", SkillPlace.Home, DateTime.UnixEpoch, [], false);

    private static ChatMessage Invoked(Conversation convo, string body, string arg) =>
        convo.UserRecord(SkillInvocation.Message(S(body), arg), skill: SkillInvocation.Mark(S(body), arg));

    private const string Kept = @"the user invoked deploy. its instructions are in C:\h\skills\deploy\SKILL.md and no longer in this conversation.";

    public static TheoryData<string> Bodies => new() { "PLANTED STEP 71c2", Body };

    private static void HoldsWhereNotBody(string kept)
    {
        Assert.Equal(Kept + "\n\nargument the user typed: staging", kept);
        Assert.DoesNotContain("PLANTED", kept, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void A_TURN_COMPACTED_INSIDE_A_SKILL_CONTINUES_FROM_WHERE_THE_SKILL_IS(string body) =>
        HoldsWhereNotBody(AgentLoop.PromptOf(Invoked(new Conversation("sys"), body, "staging")));

    [Theory]
    [MemberData(nameof(Bodies))]
    public void COMPACT_KEEPS_WHERE_THE_SKILL_IS_AS_THE_LAST_EXCHANGE(string body)
    {
        var convo = new Conversation("sys");
        convo.Load([Invoked(convo, body, "staging")]);
        convo.AddAssistant("done");

        HoldsWhereNotBody(Gatto.Repl.Repl.LastTextExchange(convo)!.Value.User);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void THE_HARSH_RETRY_KEEPS_WHERE_THE_SKILL_IS(string body)
    {
        var convo = new Conversation("sys");
        convo.Load([Invoked(convo, body, "staging")]);

        var shaped = Compactor.HarshShape(convo.Messages, 32768, 4.0);

        HoldsWhereNotBody(shaped.Last(m => m.Role == "user").Content!);
    }

    [Fact]
    public void WITH_NO_ARGUMENT_THE_KEPT_TEXT_IS_ONE_LINE() =>
        Assert.Equal(Kept, AgentLoop.PromptOf(Invoked(new Conversation("sys"), "PLANTED STEP", "")));
}
