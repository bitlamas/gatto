using Gatto.Core.Repos;

namespace Gatto.Tests;

//the two forms a user types for a repository, and the one gatto.json keeps
public class RepoAddressTests
{
    [Theory]
    [InlineData("someone/tools", "someone/tools")]
    [InlineData("https://github.com/someone/tools", "someone/tools")]
    [InlineData("HTTPS://GitHub.com/Someone/Tools", "someone/tools")]
    [InlineData("https://github.com/someone/tools/", "someone/tools")]
    [InlineData("https://github.com/someone/tools.git", "someone/tools")]
    [InlineData("https://github.com/someone/tools.git/", "someone/tools")]
    [InlineData("  someone/tools  ", "someone/tools")]
    [InlineData("a-b/c.d_e-f", "a-b/c.d_e-f")]
    public void A_FORM_THE_USER_TYPES_READS_AS_ITS_SHORT_FORM(string typed, string text)
    {
        Assert.True(RepoAddress.TryParse(typed, out var a));
        Assert.Equal(text, a.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("someone")]
    [InlineData("someone/tools/more")]
    [InlineData("http://github.com/someone/tools")]
    [InlineData("https://gitlab.example/someone/tools")]
    [InlineData("some_one/tools")]
    [InlineData("someone/.")]
    [InlineData("someone/..")]
    [InlineData("someone/to ols")]
    [InlineData("/tools")]
    [InlineData("someone/")]
    public void ANY_OTHER_FORM_IS_REFUSED(string typed) => Assert.False(RepoAddress.TryParse(typed, out _));

    [Fact]
    public void THE_OWNER_AND_THE_REPO_HAVE_THEIR_LENGTHS()
    {
        Assert.True(RepoAddress.TryParse(new string('a', 39) + "/r", out _));
        Assert.False(RepoAddress.TryParse(new string('a', 40) + "/r", out _));
        Assert.True(RepoAddress.TryParse("o/" + new string('r', 100), out _));
        Assert.False(RepoAddress.TryParse("o/" + new string('r', 101), out _));
    }

    [Fact]
    public void TWO_SPELLINGS_ARE_ONE_REPOSITORY()
    {
        RepoAddress.TryParse("https://github.com/Someone/Tools.git", out var a);
        RepoAddress.TryParse("someone/TOOLS", out var b);
        Assert.Equal(a, b);
    }

    [Fact]
    public void THE_SHORT_FORM_REFUSES_A_URL_AND_FOLDS_CASE()
    {
        Assert.False(RepoAddress.TryParseShort("https://github.com/someone/tools", out _));
        Assert.True(RepoAddress.TryParseShort("Someone/Tools", out var a));
        Assert.Equal("someone/tools", a.Text);
    }

    [Fact]
    public void A_FILE_IS_READ_FROM_THE_DEFAULT_BRANCH_ROOT() =>
        Assert.Equal("https://raw.githubusercontent.com/someone/tools/HEAD/index.json",
            new RepoAddress("someone", "tools").Raw("index.json").ToString());
}
