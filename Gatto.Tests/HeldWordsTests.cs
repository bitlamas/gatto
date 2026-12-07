using Gatto.Roles.Serve;

namespace Gatto.Tests;

//every sentence that names the servers held joins them one way, and one name reads as it always has
public class HeldWordsTests
{
    [Fact]
    public void One_name_reads_alone_and_singular() =>
        Assert.Equal(("a", false), HeldWords.Of(["a"]));

    [Fact]
    public void Two_names_join_with_and() =>
        Assert.Equal(("a and b", true), HeldWords.Of(["a", "b"]));

    [Fact]
    public void Three_names_take_commas_and_a_last_and() =>
        Assert.Equal(("a, b and c", true), HeldWords.Of(["a", "b", "c"]));
}
