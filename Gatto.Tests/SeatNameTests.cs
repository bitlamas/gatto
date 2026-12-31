using Gatto.Core.Home;
using Gatto.Roles;

namespace Gatto.Tests;

//one formatter names a seat for the inbox address, a letter's read-by line and a context provider
public class SeatNameTests
{
    [Fact]
    public void A_CLOUD_ID_WITH_A_SLASH_AND_A_COLON_IS_ONE_FOLDER_NAME() =>
        Assert.Equal("gatto/openrouter-qwen-free/coder", SeatName.Of("openrouter/qwen:free", "coder"));

    [Fact]
    public void A_GGUF_PATH_IS_NAMED_BY_ITS_FILE_STEM() =>
        Assert.Equal("gatto/tiny-q4/coder", SeatName.Of(@"D:\weights\tiny-q4.gguf", "coder"));

    [Fact]
    public void NO_ROLE_IS_THE_SEGMENT_DEFAULT() =>
        Assert.Equal("gatto/m/default", SeatName.Of("m", RoleFile.DefaultName));
}
