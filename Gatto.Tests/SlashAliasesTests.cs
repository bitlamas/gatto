using Gatto.Repl.Commands;

namespace Gatto.Tests;

//an alias rewrites into the declared command before the gate and completes like one, and no alias row reaches the table or its render
public class SlashAliasesTests
{
    [Theory]
    [InlineData("/exit", "/quit")]
    [InlineData("/clear", "/new")]
    [InlineData("/rename", "/name")]
    public void An_alias_alone_gives_its_command(string alias, string command) =>
        Assert.Equal(command, SlashAliases.Resolve(alias));

    [Fact]
    public void An_argument_rides_through_the_rewrite() =>
        Assert.Equal("/name a b", SlashAliases.Resolve("/rename a b"));

    [Fact]
    public void Surrounding_whitespace_is_trimmed() =>
        Assert.Equal("/quit", SlashAliases.Resolve("  /exit  "));

    [Theory]
    [InlineData("//exit")]
    [InlineData("say /exit")]
    [InlineData("/exi")]
    [InlineData("/exits")]
    [InlineData("/Exit")]
    [InlineData("/quit")]
    [InlineData("hello")]
    [InlineData("")]
    public void Anything_else_comes_back_as_the_same_string(string input) =>
        Assert.Same(input, SlashAliases.Resolve(input));

    [Fact]
    public void The_gate_passes_a_rewritten_alias() =>
        Assert.False(SlashGate.GateSlash(SlashAliases.Resolve("/exit"), SlashCommands.All).Refused);

    [Fact]
    public void An_undeclared_twin_of_an_alias_is_still_refused()
    {
        var g = SlashGate.GateSlash("/exi", SlashCommands.All);
        Assert.True(g.Refused);
        Assert.Equal(SlashGate.UnknownCommandLine("/exi"), g.Refusal);
    }

    [Fact]
    public void No_alias_reaches_the_command_table_or_its_plain_render()
    {
        var plain = SlashCommands.RenderPlain(SlashCommands.All);
        foreach (var (alias, command) in SlashAliases.All)
        {
            Assert.DoesNotContain(SlashCommands.All, c => c.Name == alias);
            Assert.Contains(SlashCommands.All, c => c.Name == command);
            Assert.DoesNotContain(alias, plain, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_names_are_the_aliases_of_the_pairs()
    {
        Assert.Equal(["/exit", "/clear", "/rename"], SlashAliases.Names);
        Assert.Equal(SlashAliases.All.Select(p => p.Alias), SlashAliases.Names);
    }

    //completion offers each alias after the whole table, wearing its command's arguments and summary, and an alias whose command is absent is left out
    [Fact]
    public void Completion_rows_are_the_table_then_each_alias_as_its_command()
    {
        var rows = SlashAliases.Completing(SlashCommands.All);

        Assert.Equal(SlashCommands.All, rows.Take(SlashCommands.All.Count));
        Assert.Equal(["/exit", "/clear", "/rename"], rows.Skip(SlashCommands.All.Count).Select(c => c.Name));
        var rename = rows.Single(c => c.Name == "/rename");
        var name = SlashCommands.All.Single(c => c.Name == "/name");
        Assert.Equal((name.Args, name.Summary), (rename.Args, rename.Summary));

        Assert.Equal(["/exit"], SlashAliases.Completing([SlashCommands.All.Single(c => c.Name == "/quit")]).Skip(1).Select(c => c.Name));
    }

    private static ConsoleKeyInfo Typed(char c) => new(c, ConsoleKey.NoName, false, false, false);

    //the composer ghosts the rest of an alias and the arguments of the command it stands for
    [Fact]
    public async Task THE_COMPOSER_GHOSTS_AN_ALIAS_WITH_ITS_COMMANDS_ARGUMENTS()
    {
        var h = new Gatto.Tests.Fakes.RichReplHarness(Path.GetTempPath());
        h.Keys.Key(Typed('/')).Key(Typed('r')).Key(Typed('e')).Key(Typed('n'));
        await h.RunUntilAsync(() => h.Written().Contains("ame [text]", StringComparison.Ordinal));
    }

    //a Tab completes an alias like any command, and the completed alias runs as its command
    [Fact]
    public async Task TAB_COMPLETES_AN_ALIAS_AND_IT_RUNS_AS_ITS_COMMAND()
    {
        var h = new Gatto.Tests.Fakes.RichReplHarness(Path.GetTempPath());
        h.Keys.Key(Typed('/')).Key(Typed('e')).Key(Typed('x')).Key(Typed('i'))
            .Key(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false))
            .Line("");
        await h.RunAsync();
        Assert.DoesNotContain(SlashGate.UnknownCommandLine("/exi"), h.Written(), StringComparison.Ordinal);
    }
}
