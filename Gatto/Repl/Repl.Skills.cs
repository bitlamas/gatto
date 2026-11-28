using Gatto.Core.Skills;
using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Repl;

//the /skills panel on the composer task, at rest and while a turn runs, read-only as /tools is
public sealed partial class Repl
{
    private static readonly FooterKey[] SkillsKeys = [new("Enter", "detail"), new("Esc", "close")];

    //a throw out of the panel is said on a system line between blocks, the editor's key catch would drop it silently
    private void OpenSkillsOrSay(RichState s)
    {
        try { OpenSkills(s); }
        catch (Exception ex)
        {
            lock (s.Gate) s.Renderer.CommitSystemBetweenBlocks(ex.Message, transient: true);
        }
    }

    private SkillSet HeldSkills() => listSkills?.Invoke() ?? SkillSet.Empty;

    private IReadOnlyList<SkillRow> ListedSkills() => listedSkills?.Invoke() ?? [];

    //an empty set still opens, with one dim row, so the command answers what it was asked
    private void OpenSkills(RichState s)
    {
        var set = HeldSkills();
        var listed = ListedSkills();
        var skills = SkillsPanel.Ordered(set);
        var chrome = _chrome ?? new Gatto.Repl.Render.Chrome.ChromeHandle { Painter = s.Painter, Renderer = s.Renderer };
        if (chrome.Painter is not { Alive: true } || s.Pump is null) return;
        using var hold = TakePanelSlot(s, out var close);
        if (hold is null) return;
        //the count is of skills, so a folder that is not one never reads as found
        var fields = new PanelFields("skills", SkillsKeys, Count: $"{skills.Count} found", Role: roleName, LabelInk: Theme.ToolName,
            DetailEndFirst: false,
            DetailOf: i => i < skills.Count
                ? SkillsPanel.Detail(skills[i], listed, skillsList, s.Glyphs)
                : SkillsPanel.Detail(set.NotSkills[i - skills.Count]),
            EmptyRows: [new DetailRow(SkillsPanel.Empty, Dim: true)]);
        var spec = new SelectSpec([], null, SkillsPanel.Rows(set), FooterHint: null, Numbered: false, Close: close.Token, Panel: fields);
        if (close.IsCancellationRequested) return;   //a prompt that took the slot before the first frame closes it as a re-entry would
        new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, chrome, s.Glyphs).ShowPanel(spec, wait: false);
    }

    //the plain face's listing, each row sanitized since a description and a folder name come from files gatto did not write
    private IEnumerable<string> SkillsLines() =>
        SkillsPanel.Lines(HeldSkills(), ListedSkills(), skillsList).Select(TermText.Sanitize);
}
