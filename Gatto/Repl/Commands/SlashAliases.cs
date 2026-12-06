namespace Gatto.Repl.Commands;

//commands typed from muscle memory that stand in for a declared one, resolved before the gate. the ghost and Tab offer them, /help and the table never do
internal static class SlashAliases
{
    //alias then command, each pair resolved to the declared command's own name
    public static readonly (string Alias, string Command)[] All =
    [
        ("/exit", "/quit"),
        ("/clear", "/new"),
        ("/rename", "/name"),
    ];

    //the alias names, so an extension registering one is refused at load as one registering the command is
    public static readonly string[] Names = [.. All.Select(p => p.Alias)];

    //the rows the ghost and Tab complete from: the table first, so a bare slash reaches every command before an alias, then each alias wearing its command's row
    public static IReadOnlyList<SlashCommands.Cmd> Completing(IReadOnlyList<SlashCommands.Cmd> known) =>
        [.. known, .. All.SelectMany(p => known.Where(c => c.Name == p.Command).Take(1).Select(c => c with { Name = p.Alias }))];

    //rewrites an alias with or without an argument to its command, anything else comes back as the same string
    public static string Resolve(string input)
    {
        var trimmed = input.Trim();
        foreach (var (alias, command) in All)
            if (SlashGate.TryMatchCommand(trimmed, alias, out var arg))
                return arg.Length == 0 ? command : command + " " + arg;
        return input;
    }
}
