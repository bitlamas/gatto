using Gatto.Terminal;

namespace Gatto.Terminal.Tests;

public class OscClipboardTests
{
    [Fact]
    public void A_COPY_GOES_TO_THE_TERMINAL_AS_BASE64_UTF8()
    {
        var terminal = new StringWriter();
        Assert.True(new OscClipboard(terminal).TrySet("gatto 猫"));
        Assert.Equal("\u001b]52;c;Z2F0dG8g54yr\u0007", terminal.ToString());
    }
}
