namespace Gatto.Cli;

//the width a command lays a table out to: the console's at a terminal, 200 through a pipe or a file, so a redirect wraps no cell
internal static class TableWidth
{
    private const int NotInteractive = 200;

    //a harness's screen answers its own width, and a real terminal answers through the console
    internal static int Of(CommandContext ctx)
    {
        if (!ctx.Interactive) return NotInteractive;
        if (ctx.Screen is { Width: > 0 } screen) return screen.Width;
        //a host without a window answers 0 or throws, and either reads as no terminal
        try { return Console.WindowWidth is > 0 and var w ? w : NotInteractive; }
        catch (Exception) { return NotInteractive; }
    }
}
