using Gatto.Core.Skills;

namespace Gatto.Tests;

//the list's order, its cut at the budget and its exact text, the part of the prompt a new skill may only append to
public class SkillListTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Skill S(string name, int minutes, SkillPlace place = SkillPlace.Home, string? description = null) =>
        new(name, description ?? "does " + name, "body", $@"C:\skills\{name}\SKILL.md", $@"C:\skills\{name}", place, Start.AddMinutes(minutes), [], false);

    [Fact]
    public void THE_BLOCK_IS_THE_HEADING_AND_ONE_ROW_OF_TWO_LINES_PER_SKILL()
    {
        var (rows, left) = SkillList.Cut([S("deploy", 0), S("lint", 1)], 1000);

        Assert.Equal(
            "## Skills (instruction files on this machine. when one fits the task, read it with read_file and follow it; otherwise leave them):\n" +
            "- deploy: does deploy\n  C:\\skills\\deploy\\SKILL.md\n" +
            "- lint: does lint\n  C:\\skills\\lint\\SKILL.md",
            SkillList.Block(rows, left));
        Assert.Null(SkillList.Block([], 0));
    }

    [Fact]
    public void A_SKILL_CREATED_LAST_WHOSE_NAME_SORTS_FIRST_IS_THE_LAST_ROW_AND_NOTHING_BEFORE_IT_MOVES()
    {
        var before = SkillList.Block(SkillList.Cut([S("m-one", 0), S("n-two", 1)], 1000).Rows, 0)!;
        var after = SkillList.Block(SkillList.Cut([S("m-one", 0), S("n-two", 1), S("aaa", 2)], 1000).Rows, 0)!;

        Assert.StartsWith(before + "\n", after, StringComparison.Ordinal);
        Assert.EndsWith("- aaa: does aaa\n  C:\\skills\\aaa\\SKILL.md", after, StringComparison.Ordinal);
    }

    [Fact]
    public void ROWS_GO_BY_CREATION_TIME_ACROSS_PLACES_AND_EQUAL_TIMES_BY_NAME()
    {
        var (rows, _) = SkillList.Cut(
            [S("c", 3, SkillPlace.Project), S("a", 1, SkillPlace.ClaudeHome), S("b", 2, SkillPlace.Home), S("z", 0, SkillPlace.Project), S("y", 0, SkillPlace.Home)], 1000);

        Assert.Equal(["y", "z", "a", "b", "c"], rows.Select(r => r.Name));
    }

    [Fact]
    public void PAST_THE_BUDGET_THE_NEWEST_ARE_LEFT_OUT_AND_COUNTED()
    {
        var five = new[] { S("e-old", 0), S("f-old", 1), S("g-old", 2), S("a-new", 3), S("b-new", 4) };
        var three = SkillList.Block(SkillList.Cut(five[..3], 1000).Rows, 0)!;
        //a budget that fits the three oldest and the left-out line, and not a fourth row
        var budget = (int)Math.Ceiling((three.Length + "\n[2 more skills are not listed here]".Length) / 3.3);

        var (rows, left) = SkillList.Cut(five, budget);

        Assert.Equal(["e-old", "f-old", "g-old"], rows.Select(r => r.Name));
        Assert.Equal(2, left);
        Assert.EndsWith("\n[2 more skills are not listed here]", SkillList.Block(rows, left), StringComparison.Ordinal);
        Assert.EndsWith("\n[1 more skill is not listed here]", SkillList.Block(rows, 1), StringComparison.Ordinal);
        Assert.DoesNotContain("more skill", SkillList.Block(rows, 0), StringComparison.Ordinal);
    }

    [Fact]
    public void AN_UNKNOWN_WINDOW_TAKES_THE_FLOOR()
    {
        Assert.Equal(Gatto.Cli.GattoApp.DerivedMemoryBudget(null), Gatto.Cli.Launch.LaunchState.SkillsBudget(null));
        Assert.Equal(Gatto.Cli.GattoApp.DerivedMemoryBudget(65536), Gatto.Cli.Launch.LaunchState.SkillsBudget(
            new Gatto.Roles.Models.Model("m", new Gatto.Roles.Models.ModelProfile([new Gatto.Roles.Models.ModelFile("m.gguf", null, true)], 1234, 65536, null, null, null, null, null, []), null, null)));
    }

    [Fact]
    public void A_DESCRIPTION_PAST_300_CHARACTERS_IS_CUT_AND_ENDS_IN_DOTS()
    {
        var long301 = new string('x', 300) + "y";

        var row = Assert.Single(SkillList.Cut([S("long", 0, description: long301)], 1000).Rows);

        Assert.Equal(new string('x', 300) + "...", row.Description);
        Assert.Equal(new string('x', 300), Assert.Single(SkillList.Cut([S("fits", 0, description: new string('x', 300))], 1000).Rows).Description);
    }
}
