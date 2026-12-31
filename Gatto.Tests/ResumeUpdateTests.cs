using Gatto.Core.Client;
using Xunit;
using Gatto.Core.Session;

namespace Gatto.Tests;

public sealed class ResumeUpdateTests
{
    private static BaselineSources S(string? date = "2026-09-28", string? memory = "- fact one\n- fact two",
        (string Path, string Sha)[]? files = null, (string Ext, string Line)[]? policy = null, string role = "r", string model = "m") =>
        new(date, memory,
            (files ?? new[] { (@"C:\proj\GATTO.md", "aa") }).Select(f => new ContextFileMark(f.Path, f.Sha)).ToList(),
            (policy ?? new[] { ("web_search", "search when asked") }).Select(p => new PolicyMark(p.Ext, p.Line)).ToList(), role, model);

    private static string? Text(BaselineSources was, BaselineSources now, string? role = null, string? model = null) =>
        ResumeUpdate.Text(ResumePlan.Delta(was, now), role, model);

    [Fact]
    public void No_change_is_no_update()
    {
        Assert.True(ResumePlan.Delta(S(), S()).IsEmpty);
        Assert.Null(Text(S(), S()));
    }

    [Fact]
    public void Each_source_alone_gives_its_own_line()
    {
        const string first = "[gatto: this session was resumed. These facts changed since it began.]";
        Assert.Equal(first + "\nToday's date is now 2026-09-29.", Text(S(), S(date: "2026-09-29")));
        Assert.Equal(first + "\nProject memory changed. Added: - fact three Removed: - fact one",
            Text(S(), S(memory: "- fact two\n- fact three")));
        Assert.Equal(first + @"\nContext file changed: C:\proj\GATTO.md (read it again before relying on it).".Replace(@"\n", "\n"),
            Text(S(), S(files: new[] { (@"C:\proj\GATTO.md", "bb") })));
        Assert.Equal(first + @"\nContext file added: C:\proj\b.md. Context file removed: C:\proj\GATTO.md.".Replace(@"\n", "\n"),
            Text(S(), S(files: new[] { (@"C:\proj\b.md", "cc") })));
        Assert.Equal(first + "\nExtension policy for web_search is now: search only when asked. Extension policy for ask_user no longer applies.",
            Text(S(policy: new[] { ("ask_user", "ask"), ("web_search", "search when asked") }), S(policy: new[] { ("web_search", "search only when asked") })));
        Assert.Equal(first + "\nThe role instructions changed. The current text replaces the earlier one:\nbe a coder",
            Text(S(), S(role: "r2"), role: "be a coder"));
        Assert.Equal(first + "\nThe model instructions changed. The current text replaces the earlier one:\nthink first",
            Text(S(), S(model: "m2"), model: "think first"));
    }

    [Fact]
    public void Every_source_at_once_keeps_the_order()
    {
        var text = Text(S(), S(date: "2026-09-29", memory: "- fact one", files: new[] { (@"C:\proj\GATTO.md", "bb") },
            policy: Array.Empty<(string, string)>(), role: "r2", model: "m2"), "role text", "model text")!;
        var order = new[] { "Today's date", "Project memory", "Context file changed", "Extension policy", "The role instructions", "The model instructions" }
            .Select(s => text.IndexOf(s, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.OrderBy(i => i), order);
    }

    [Fact]
    public void A_context_file_is_named_and_never_quoted()
    {
        var content = "PLANTED CONTEXT 7c1e";
        var text = Text(S(), S(files: new[] { (@"C:\proj\GATTO.md", BaselineMarks.Sha256Hex(content)) }))!;
        Assert.Contains(@"C:\proj\GATTO.md", text, StringComparison.Ordinal);
        Assert.DoesNotContain(content, text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_truncation_note_is_not_a_fact()
    {
        Assert.True(ResumePlan.Delta(S(memory: "- fact one\n[2 more facts are not listed here]"), S(memory: "- fact one\n[1 more fact is not listed here]")).IsEmpty);
    }

    [Fact]
    public void A_fact_in_brackets_is_still_a_fact()
    {
        Assert.False(ResumePlan.Delta(S(memory: "- fact one"), S(memory: "- fact one\n[a note the user keeps in brackets]")).IsEmpty);
    }

    [Fact]
    public void The_effective_sources_are_the_newest_update_under_this_baseline()
    {
        var stored = new SessionBaseline(2, "generalist", "test-model", "all", new ThinkingMark(null, null), new List<ToolMark>(), S());
        var older = new SessionUpdate("older", S(date: "2026-09-01"), 1);
        var current = new SessionUpdate("current", S(date: "2026-09-29"), 2);
        var newest = new SessionUpdate("newest", S(date: "2026-09-30"), 2);
        ChatMessage U(SessionUpdate? u) => new("user", "typed", Update: u);
        Assert.Equal("2026-09-28", ResumePlan.EffectiveSources(stored, new[] { U(null), U(older) }).Date);
        Assert.Equal("2026-09-30", ResumePlan.EffectiveSources(stored, new[] { U(current), U(older), U(newest) }).Date);
    }

    private static BaselineSources Rows(params (string Name, string Sha)[] rows) =>
        S() with { Skills = rows.Length == 0 ? null : rows.Select(r => new SkillRowMark(r.Name, $@"C:\h\skills\{r.Name}\SKILL.md", r.Sha)).ToList() };

    //each skill whose row moved is a line with its path, after the context files, and the short line names it
    [Fact]
    public void A_SKILL_ADDED_REMOVED_OR_CHANGED_IS_A_LINE_WITH_ITS_PATH()
    {
        const string first = "[gatto: this session was resumed. These facts changed since it began.]";
        var delta = ResumePlan.Delta(Rows(("kept", "k"), ("gone", "g"), ("edited", "e1")), Rows(("kept", "k"), ("edited", "e2"), ("added", "a")));

        Assert.Equal(first
            + "\nSkill added: added (C:\\h\\skills\\added\\SKILL.md)."
            + "\nSkill removed: gone (C:\\h\\skills\\gone\\SKILL.md)."
            + "\nSkill changed: edited (C:\\h\\skills\\edited\\SKILL.md).", ResumeUpdate.Text(delta, null, null));
        Assert.Equal("told the model what changed: added, gone, edited", ResumeUpdate.Line(ResumeDecision.Replay, delta, null, @"C:\proj"));
        Assert.True(ResumePlan.Delta(Rows(), S() with { Skills = [] }).IsEmpty);
        Assert.True(ResumePlan.Delta(Rows(("kept", "k")), Rows(("kept", "k"))).IsEmpty);
    }

    //a block is carried whole, after the model instructions, and one that went is a sentence of its own
    [Fact]
    public void A_CHANGED_BLOCK_IS_CARRIED_WHOLE_AFTER_THE_MODEL_INSTRUCTIONS_AND_A_GONE_ONE_IS_SAID()
    {
        const string first = "[gatto: this session was resumed. These facts changed since it began.]";
        var was = S() with { Blocks = [new("gone", "g"), new("notes", "old")] };
        var now = S(model: "m2") with { Blocks = [new("notes", "line one\nline two")] };

        Assert.Equal(first
            + "\nThe model instructions changed. The current text replaces the earlier one:\nthink first"
            + "\nContext from extension notes changed. The current text replaces the earlier one:\nline one\nline two"
            + "\nContext from extension gone no longer applies. Its text above is out of date.", Text(was, now, model: "think first"));
    }
}
