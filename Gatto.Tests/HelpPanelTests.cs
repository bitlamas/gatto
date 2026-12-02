using Gatto.Repl.Commands;
using Gatto.Terminal;

namespace Gatto.Tests;

//the help panel's rows with no loop: the commands as the table lists them
public class HelpPanelTests
{
    [Fact]
    public void A_command_row_is_its_name_and_args_its_gloss_and_a_registered_row_s_file()
    {
        var rows = HelpPanel.Commands([.. SlashCommands.All, new SlashCommands.Cmd("/card", "[name]", "draw a card", Source: "cards.csx")]);

        Assert.Equal("/help", rows[0].Label);
        Assert.Equal("this screen", rows[0].Description);
        Assert.Equal("/help", rows[0].Key);
        Assert.Null(rows[0].Trail);
        Assert.Equal("/card [name]", rows[^1].Label);
        Assert.Equal("/card", rows[^1].Key);
        Assert.Equal("cards.csx", Assert.Single(rows[^1].Trail!).Text);
        Assert.Equal(Theme.Dim, rows[^1].Trail![0].Ink);
    }
}
