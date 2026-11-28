using Gatto.Core.Skills;

namespace Gatto.Tests;

//the frontmatter gatto reads by hand: plain, quoted and block values, and each shape that is not a skill with its reason
public class SkillFileTests
{
    private static SkillFile Read(string text, string folder = "folder-name")
    {
        var file = SkillFile.Parse(text, folder, out var reason);
        Assert.Null(reason);
        return Assert.IsType<SkillFile>(file);
    }

    private static string Refused(string text, string folder = "folder-name")
    {
        Assert.Null(SkillFile.Parse(text, folder, out var reason));
        return reason!;
    }

    [Fact]
    public void PLAIN_KEYS_ARE_READ_AND_THE_BODY_FOLLOWS()
    {
        var f = Read("---\nname: code-review\ndescription: review a diff\n---\n# Steps\n1. read it\n");

        Assert.Equal("code-review", f.Name);
        Assert.Equal("review a diff", f.Description);
        Assert.Equal("# Steps\n1. read it\n", f.Body);
        Assert.Empty(f.OtherKeys);
    }

    [Fact]
    public void A_QUOTED_DESCRIPTION_LOSES_ITS_QUOTES()
    {
        Assert.Equal("say \"hi\": twice", Read("---\ndescription: \"say \\\"hi\\\": twice\"\n---\nbody").Description);
        Assert.Equal("it's [here]", Read("---\ndescription: 'it''s [here]'\n---\nbody").Description);
    }

    [Theory]
    [InlineData("|")]
    [InlineData(">")]
    [InlineData(">-")]
    public void A_BLOCK_DESCRIPTION_IS_JOINED_WITH_SINGLE_SPACES(string mark)
    {
        var f = Read($"---\ndescription: {mark}\n  first line\n    second line\n\n  third\nname: x\n---\nbody");

        Assert.Equal("first line second line third", f.Description);
        Assert.Equal("x", f.Name);
    }

    [Fact]
    public void A_BLOCK_NAME_IS_NOT_READ_AS_A_NAME_AND_THE_FOLDERS_STANDS()
    {
        Assert.Equal("folder-name", Read("---\nname: |\n  other\n---\nbody").Name);
    }

    [Fact]
    public void NO_FRONTMATTER_TAKES_THE_FOLDERS_NAME_AND_THE_FIRST_LINE()
    {
        var f = Read("\n\n  Deploy the site  \nthen check it\n");

        Assert.Equal("folder-name", f.Name);
        Assert.Equal("Deploy the site", f.Description);
    }

    [Fact]
    public void AN_UNCLOSED_FRONTMATTER_IS_NOT_A_SKILL() =>
        Assert.Equal(SkillFile.Unclosed, Refused("---\nname: x\ndescription: y\n"));

    [Theory]
    [InlineData("")]
    [InlineData("  \n\n")]
    [InlineData("\uFEFF\r\n")]
    public void AN_EMPTY_FILE_IS_NOT_A_SKILL(string text) => Assert.Equal(SkillFile.Empty, Refused(text));

    [Theory]
    [InlineData("---\n- a list\n---\nbody")]
    [InlineData("---\nname: \"open\n---\nbody")]
    [InlineData("---\njust words\n---\nbody")]
    public void A_FRONTMATTER_THAT_DOES_NOT_PARSE_IS_NOT_A_SKILL(string text) => Assert.Equal(SkillFile.Unparsed, Refused(text));

    [Fact]
    public void NESTED_AND_OTHER_KEYS_ARE_NAMED_AND_NOT_READ()
    {
        var f = Read("---\nname: x\nallowed-tools:\n  - Read\n  - Bash\nmetadata:\n  author: someone\nmodel: big\n---\nbody");

        Assert.Equal(["allowed-tools", "metadata", "model"], f.OtherKeys);
        Assert.Equal("body", f.Description);
    }

    [Fact]
    public void A_BOM_AND_CRLF_READ_AS_THE_SAME_FILE_WITHOUT_THEM()
    {
        var plain = Read("---\nname: x\ndescription: y\n---\nline one\nline two\n");
        var windows = Read("\uFEFF---\r\nname: x\r\ndescription: y\r\n---\r\nline one\r\nline two\r\n");

        Assert.Equal(plain, windows with { OtherKeys = plain.OtherKeys });
        Assert.Equal(plain.Body, windows.Body);
    }

    [Theory]
    [InlineData("code-review")]
    [InlineData("pdf2")]
    [InlineData("a.b_c-d")]
    public void A_TOKEN_IS_A_NAME(string name) => Assert.Equal(name, Read($"---\nname: {name}\n---\nbody").Name);

    [Theory]
    [InlineData("code review")]
    [InlineData("code/review")]
    [InlineData("caf\u00E9")]
    public void A_NAME_THAT_IS_NOT_ONE_TOKEN_FALLS_BACK_TO_THE_FOLDERS(string name) =>
        Assert.Equal("folder-name", Read($"---\nname: \"{name}\"\n---\nbody").Name);

    [Fact]
    public void A_FOLDER_NAMED_WITH_A_SPACE_AND_NO_VALID_NAME_IS_NOT_A_SKILL() =>
        Assert.Equal(SkillFile.Untypable, Refused("---\nname: two words\n---\nbody", "my skill"));

    [Fact]
    public void A_NAME_PAST_64_CHARACTERS_IS_NOT_ONE()
    {
        Assert.True(SkillName.Valid(new string('a', 64)));
        Assert.False(SkillName.Valid(new string('a', 65)));
        Assert.False(SkillName.Valid(""));
    }

    //the forms another harness or a YAML writer puts in a file, each read as that writer meant it
    [Fact]
    public void A_LIST_AT_THE_MARGIN_UNDER_A_KEY_IS_THAT_KEYS()
    {
        var f = Read("---\nname: x\nallowed-tools:\n- Read\n- Grep\ndescription: d\n---\nbody");

        Assert.Equal(["allowed-tools"], f.OtherKeys);
        Assert.Equal("d", f.Description);
    }

    [Fact]
    public void A_COMMENT_AFTER_A_VALUE_IS_NOT_THE_VALUE()
    {
        Assert.Equal("ship it", Read("---\ndescription: \"ship it\" # note\n---\nbody").Description);
        Assert.Equal("release", Read("---\nname: release # the release skill\n---\nbody", "my-folder").Name);
        Assert.Equal("it's here", Read("---\ndescription: 'it''s here' # a note\n---\nbody").Description);
    }

    [Fact]
    public void A_PLAIN_VALUE_GOES_ON_OVER_ITS_INDENTED_LINES()
    {
        Assert.Equal("Use this when the user wants to ship the site to production",
            Read("---\ndescription: Use this when the user wants to ship\n  the site to production\nname: x\n---\nbody").Description);
        Assert.Equal("on the next line", Read("---\ndescription:\n  on the next line\n---\nbody").Description);
    }

    [Fact]
    public void BLANK_LINES_BEFORE_THE_FRONTMATTER_LEAVE_IT_READ()
    {
        var f = Read("\n\n---\nname: x\ndescription: d\n---\nbody");

        Assert.Equal(("x", "d", "body"), (f.Name, f.Description, f.Body));
    }

    [Fact]
    public void A_QUOTE_FOLLOWED_BY_TEXT_THAT_IS_NO_COMMENT_DOES_NOT_PARSE() =>
        Assert.Equal(SkillFile.Unparsed, Refused("---\ndescription: \"ship\" it\n---\nbody"));
}
