using Gatto.Repl.Commands;

namespace Gatto.Tests;

//where no person holds the terminal only the bare listings and the quit answer a command, and text, an escape and an unknown name go on as they do
public class SlashGateNoTerminalTests
{
    private static readonly IReadOnlyList<SlashCommands.Cmd> Rows = [.. SlashCommands.All, new SlashCommands.Cmd("/card", "[x]", "a registered command", Source: "card.csx")];

    [Theory]
    [InlineData("/wild")]
    [InlineData("/wild always")]
    [InlineData("/wild never")]
    [InlineData("/safe")]
    [InlineData("/save out.md")]
    [InlineData("/new")]
    [InlineData("/model x")]
    [InlineData("/role x")]
    [InlineData("/name x")]
    [InlineData("/inbox")]
    [InlineData("/sandbox on")]
    [InlineData("/login")]
    [InlineData("/compact")]
    [InlineData("/init")]
    [InlineData("/remember x")]
    [InlineData("/extensions add x")]
    [InlineData("/permissions")]
    [InlineData("/permissions all")]
    [InlineData("/permissions revoke 1")]
    [InlineData("/tasks")]
    [InlineData("/tasks kill 1")]
    [InlineData("/context")]
    [InlineData("/usage")]
    [InlineData("/card x")]
    public void A_COMMAND_OUTSIDE_THE_LISTINGS_IS_REFUSED_BY_ITS_FIRST_TOKEN(string line) =>
        Assert.Equal(SlashGate.NoTerminalLine(SlashGate.FirstToken(line)), SlashGate.NoTerminalRefusal(line, Rows));

    [Theory]
    [InlineData("/help")]
    [InlineData("/quit")]
    [InlineData("/tools")]
    [InlineData("/skills")]
    [InlineData("/extensions")]
    [InlineData("hello")]
    [InlineData("//wild always")]
    [InlineData("/deploy now")]
    [InlineData("/nope")]
    public void A_BARE_LISTING_TEXT_AN_ESCAPE_A_SKILL_AND_AN_UNKNOWN_NAME_ARE_NOT_REFUSED_HERE(string line) =>
        Assert.Null(SlashGate.NoTerminalRefusal(line, Rows));

    [Fact]
    public void THE_LINE_NAMES_THE_COMMAND() =>
        Assert.Equal("/wild runs only at a terminal", SlashGate.NoTerminalLine("/wild"));
}
