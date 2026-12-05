using Gatto.Cli.Install;
using Gatto.Core.Home;
using Gatto.Terminal;

namespace Gatto.Cli;

//null means production, only a harness passes a context. everything a funnel screen shows goes through Out, the raw console stays empty on a themed step
internal sealed record CommandContext(
    TextWriter Out, string Home, bool Interactive, Theme? Theme,
    ITermSurface? Screen = null, IKeySource? Keys = null,
    Func<string>? ProbeMachine = null, VersionStamp? Stamp = null,
    TerminalFacts? Terminal = null,   //null reads the process once, a harness sets the two facts the refusal reads
    Gatto.Core.Repos.Fetch? Fetch = null)   //null reads repositories over the network, a harness answers each request itself
{
    //resolves the home, the interactivity and the chrome from the process, nothing new decided here
    public static CommandContext Production()
    {
        var home = GattoHome.Resolve();
        return new CommandContext(
            Console.Out,
            home,
            !Console.IsInputRedirected && !Console.IsOutputRedirected,
            CommandBanner.Chrome(home));
    }

    //the designed surface for this context, built per call (CliSurface holds no state of its own)
    public CliSurface Surface() => new(Out, Theme, CommandBanner.GlyphsFor(Home));

    //the real consent prompt, drawn on the screen and keys this context names (built here, so only the command that asks pays)
    public UninstallConsent.Asker Prompter(string footer = UninstallConsent.Footer) =>
        UninstallConsent.Prompter(Theme, Screen ?? new ConsoleSurface(), Keys ?? new ConsoleKeySource(),
            CommandBanner.GlyphsFor(Home), footer);
}
