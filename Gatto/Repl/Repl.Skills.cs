using Gatto.Core.Skills;
using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Repl;

//the /skills panel on the composer task, at rest and while a turn runs, read-only as /tools is
public sealed partial class Repl
{
    private static readonly FooterKey[] SkillsKeys = [new("Enter", "detail"), new("Esc", "close")];
    private static readonly FooterKey[] SkillsComposeKeys = [new("Enter", "compose"), new("Esc", "close")];

    //a throw out of the panel is said on a system line between blocks, the editor's key catch would drop it silently. the answer is the text Enter composed
    private string? OpenSkillsOrSay(RichState s)
    {
        try { return OpenSkills(s); }
        catch (Exception ex)
        {
            lock (s.Gate) s.Renderer.CommitSystemBetweenBlocks(ex.Message, transient: true, SystemTone.Fail);
            return null;
        }
    }

    private SkillSet HeldSkills() => listSkills?.Invoke() ?? SkillSet.Empty;

    private IReadOnlyList<SkillRow> ListedSkills() => listedSkills?.Invoke() ?? [];

    //an empty set still opens, with one dim row, so the command answers what it was asked. a skill a name invokes is composed on Enter as /help composes, any other row opens its detail
    private string? OpenSkills(RichState s)
    {
        var set = HeldSkills();
        var listed = ListedSkills();
        var skills = SkillsPanel.Ordered(set);
        var invocable = InvocableSkills().Select(k => k.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Composes(int i) => i < skills.Count && invocable.Contains(skills[i].Path);
        var chrome = _chrome ?? new Gatto.Repl.Render.Chrome.ChromeHandle { Painter = s.Painter, Renderer = s.Renderer };
        if (chrome.Painter is not { Alive: true } || s.Pump is null) return null;
        using var hold = TakePanelSlot(s, out var close);
        if (hold is null) return null;
        //the count is of skills, so a folder that is not one never reads as found
        var fields = new PanelFields("skills", SkillsKeys, Count: $"{skills.Count} found", Role: roleName, LabelInk: Theme.ToolName,
            DetailEndFirst: false,
            KeysFor: i => Composes(i) ? SkillsComposeKeys : SkillsKeys,
            Under: new PanelUnder.Sentence(i => Composes(i) ? SkillsPanel.Under(skills[i], listed, skillsList, s.Glyphs) : null),
            DetailOf: i => Composes(i) ? null
                : i < skills.Count ? SkillsPanel.Detail(skills[i], listed, skillsList, s.Glyphs)
                : SkillsPanel.Detail(set.NotSkills[i - skills.Count]),
            EmptyRows: [new DetailRow(SkillsPanel.Empty, Dim: true)]);
        var spec = new SelectSpec([], null, SkillsPanel.Rows(set, k => invocable.Contains(k.Path)), FooterHint: null, Numbered: false, Close: close.Token, Panel: fields);
        if (close.IsCancellationRequested) return null;   //a prompt that took the slot before the first frame closes it as a re-entry would
        var result = new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, chrome, s.Glyphs).ShowPanel(spec, wait: false);
        return result.Outcome is SelectOutcome.Chosen(var index) && Composes(index) ? SkillInvocation.Command(skills[index].Name) + " " : null;
    }

    //the held skills a typed /<name> invokes: every one whose name no built-in, alias or extension command takes, compared ignoring case
    private IReadOnlyList<Skill> InvocableSkills() => Invocable(HeldSkills().Skills, _commands.Rows.Select(r => r.Name));

    //the one rule the REPL and -p share, so a name a command takes is never invoked by either
    internal static IReadOnlyList<Skill> Invocable(IReadOnlyList<Skill> held, IEnumerable<string> registered)
    {
        var taken = new HashSet<string>(SlashCommands.All.Select(c => c.Name).Concat(SlashAliases.Names).Concat(registered), StringComparer.OrdinalIgnoreCase);
        return [.. held.Where(s => !taken.Contains(SkillInvocation.Command(s.Name)))];
    }

    //the typed line matched as written against the skills a name invokes, so a skill named Review is /Review
    internal static (Skill Skill, string Arg)? MatchSkill(string trimmed, IReadOnlyList<Skill> invocable)
    {
        foreach (var s in invocable)
            if (SlashGate.TryMatchCommand(trimmed, SkillInvocation.Command(s.Name), out var arg)) return (s, arg);
        return null;
    }

    //a skill's command row, which reaches the model, named by its folder and file as an extension's row is named by its script
    private IEnumerable<SlashCommands.Cmd> SkillRows() =>
        InvocableSkills().Select(s => new SlashCommands.Cmd(SkillInvocation.Command(s.Name), "[argument]", TermText.Sanitize(s.Description), ReachesModel: true,
            Source: Path.Combine(Path.GetFileName(s.Folder), SkillDiscovery.FileName)));

    private (Skill Skill, string Arg)? MatchSkill(string trimmed) => MatchSkill(trimmed, InvocableSkills());

    //the files a session already named, so a skill outside the home is named once until /new
    private readonly HashSet<string> _skillPathsSaid = new(StringComparer.OrdinalIgnoreCase);

    //the row under the typed line the first time a skill outside the home is invoked, null after
    private string? FirstPathRow(Skill skill) => skill.Place != SkillPlace.Home && _skillPathsSaid.Add(skill.Path) ? skill.Path : null;

    //the record a skill's turn runs on, built as a typed message is so it carries a resume's pending note
    private Gatto.Core.Client.ChatMessage SkillRecord(Skill skill, string arg) =>
        convo.UserRecord(SkillInvocation.Message(skill, arg), skill: SkillInvocation.Mark(skill, arg));

    //the plain face's listing, each row sanitized since a description and a folder name come from files gatto did not write
    private IEnumerable<string> SkillsLines() =>
        SkillsPanel.Lines(HeldSkills(), ListedSkills(), skillsList, k => InvocableSkills().Any(i => i.Path == k.Path)).Select(TermText.Sanitize);
}
