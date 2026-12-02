using Gatto.Terminal;
using Xunit;

namespace Gatto.Terminal.Tests.Term;

//a field a stranger wrote loses every character that reorders or hides text before it is cut, each one built from its code point
public class TermTextFieldTests
{
    private static string Cp(int v) => char.ConvertFromUtf32(v);

    [Theory]
    [InlineData(0x202E)]
    [InlineData(0x2066)]
    [InlineData(0x200E)]
    [InlineData(0x200B)]
    [InlineData(0x2060)]
    [InlineData(0xFEFF)]
    [InlineData(0x2028)]
    [InlineData(0xE0001)]
    [InlineData(0xE007F)]
    public void A_FORMAT_CHARACTER_IS_GONE(int v) =>
        Assert.Equal("abcd", TermText.Field("ab" + Cp(v) + "cd", 80, GlyphSet.Unicode));

    [Fact]
    public void CONTROLS_GO_AND_THE_ENDS_ARE_TRIMMED() =>
        Assert.Equal("a b", TermText.Field("  a" + Cp(0x1B) + " b" + Cp(0x0A) + " ", 80, GlyphSet.Unicode));

    [Fact]
    public void A_CUT_LANDS_ON_A_CELL_BOUNDARY_WITH_THE_ASCII_MARK()
    {
        var cut = TermText.Field("abcdefghij", 6, GlyphSet.Ascii);
        Assert.Equal("abc...", cut);
        Assert.Equal(6, UnicodeWidth.Of(cut));
    }

    [Fact]
    public void A_WIDE_CHARACTER_IS_NEVER_SPLIT()
    {
        var cut = TermText.Field(Cp(0x6F22) + Cp(0x5B57) + Cp(0x6F22), 4, GlyphSet.Ascii);
        Assert.True(UnicodeWidth.Of(cut) <= 4);
        Assert.DoesNotContain(Cp(0x5B57), cut);
    }
}
