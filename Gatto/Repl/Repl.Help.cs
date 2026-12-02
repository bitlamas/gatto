using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Repl;

//the /help panel on the composer task, at rest and while a turn runs: the commands and the keys, one show with two tabs
public sealed partial class Repl
{
    private static readonly FooterKey HelpEsc = new("Esc", "close");
    private static readonly FooterKey[] HelpCommandKeys = [new("Enter", "compose"), HelpEsc];
    private static readonly FooterKey[] HelpCloseKeys = [HelpEsc];

    //a throw out of the panel is said on a system line between blocks, and the composer keeps what it had
    private string? OpenHelpOrSay(RichState s)
    {
        try { return OpenHelp(s); }
        catch (Exception ex)
        {
            lock (s.Gate) s.Renderer.CommitSystemBetweenBlocks(ex.Message, transient: true, SystemTone.Fail);
            return null;
        }
    }

    //the text Enter puts in the composer, null when the panel closed on anything else. a prompt holding the slot is the answer on screen, so the open does nothing then
    private string? OpenHelp(RichState s)
    {
        var chrome = _chrome ?? new Gatto.Repl.Render.Chrome.ChromeHandle { Painter = s.Painter, Renderer = s.Renderer };
        if (chrome.Painter is not { Alive: true } || s.Pump is null) return null;
        using var hold = TakePanelSlot(s, out var close);
        if (hold is null) return null;

        //the rows the commands tab asks at each view, kept so the answer names the row the user saw
        IReadOnlyList<SlashCommands.Cmd> known = KnownCommands();
        IReadOnlyList<SelectOption> CommandRows() { known = KnownCommands(); return HelpPanel.Commands(known); }

        var tabs = new PanelTab[]
        {
            new("commands", CommandRows(), OptionsNow: CommandRows),
            new("shortcuts", [], Keys: HelpCloseKeys, Rows: HelpPanel.Shortcuts(s.Glyphs)),
        };
        var fields = new PanelFields("help", HelpCommandKeys, Tabs: tabs, Role: roleName);
        var spec = new SelectSpec([], null, tabs[0].Options, FooterHint: null, Numbered: false,
            Close: close.Token, Panel: fields);
        if (close.IsCancellationRequested) return null;   //a prompt that took the slot before the first frame closes it as a re-entry would
        var result = new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, chrome, s.Glyphs).ShowPanel(spec, wait: false);

        //a command that takes an argument gets the space it needs, and none is run from here
        return result.Outcome is SelectOutcome.Chosen(var index) && index >= 0 && index < known.Count
            ? known[index].Name + (known[index].Args.Length > 0 ? " " : "")
            : null;
    }

    private IReadOnlyList<string> ArmedToolNames() =>
        [.. (listTools?.Invoke() ?? []).Select(t => t.Name).Order(StringComparer.Ordinal)];
}
