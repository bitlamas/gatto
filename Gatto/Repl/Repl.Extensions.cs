using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Terminal;

namespace Gatto.Repl;

//the /extensions panel on the composer task, at rest and while a turn runs: one row per source, Space turns one on or off
public sealed partial class Repl
{
    private static readonly FooterKey[] ExtensionCloseKeys = [new("Esc", "close")];
    private static readonly FooterKey[] ExtensionToggleKeys = [new("Space", "on or off"), new("Esc", "close")];

    //the rows a worded /extensions answers, null for any other line, so both faces print what the CLI prints
    private async Task<IReadOnlyList<SystemLine>?> ExtensionWordsAsync(string trimmed, CancellationToken ct, ExtensionFace face)
    {
        if (!SlashGate.TryMatchCommand(trimmed, ExtensionVerbs.ReplCommand, out var arg) || ExtensionVerbs.Words(arg) is not { Count: > 0 } words) return null;
        if (extensionCommands is null) return ExtensionVerbs.UsageRows(ExtensionVerbs.ReplCommand);
        return (await ExtensionVerbs.RunRowsAsync(words, extensionCommands, _glyphs, ExtensionVerbs.ReplCommand, ct, face)).Rows;
    }

    private bool Talked() => convo.Messages.Any(m => m.Role != "system");

    //the rich face: rows committed as they come, a question in the panel slot with the turn's Esc let go, so the prompt's Esc closes the prompt alone
    private ExtensionFace RichExtensionFace(RichState s) => new(row => s.Renderer.CommitAnswer(row), (question, options) =>
    {
        CancellationTokenSource? held;
        lock (_ctsLock) { held = s.TurnCts; s.TurnCts = null; }
        try
        {
            using var slot = HoldModalSlot(s);
            var spec = new SelectSpec([], new PromptQuestion(question), [.. options.Select(o => new SelectOption(o))]);
            var outcome = new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, _chrome, s.Glyphs).Show(spec);
            return outcome is SelectOutcome.Chosen c ? c.Index : null;
        }
        finally { lock (_ctsLock) s.TurnCts = held; }
    }, Lists: true, Talked);

    //the plain face: rows printed as they come, a question as a numbered menu, and no list a bare verb could open
    private ExtensionFace PlainExtensionFace() => new(row => { foreach (var line in row.PlainRows(_glyphs, 0)) Console.WriteLine(line); }, (question, options) =>
    {
        Console.WriteLine(question);
        for (var i = 0; i < options.Count; i++) Console.WriteLine($"  {i + 1}. {options[i]}");
        while (true)
        {
            Console.Write("> ");
            if (Console.ReadLine() is not { } raw) return null;
            if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= options.Count)
                return n - 1;
            Console.WriteLine(options.Count == 2 ? "pick 1 or 2" : $"pick 1 to {options.Count}");
        }
    }, Lists: false, Talked);

    //a throw out of the panel is said on a system line between blocks, and the composer keeps what it had
    private void OpenExtensionsOrSay(RichState s)
    {
        try { OpenExtensions(s); }
        catch (Exception ex)
        {
            lock (s.Gate) s.Renderer.CommitSystemBetweenBlocks(ex.Message, transient: true, SystemTone.Fail);
        }
    }

    //a prompt holding the slot is the answer on screen, so the open does nothing then, and Enter acts on no row since the panel only toggles
    private void OpenExtensions(RichState s)
    {
        var chrome = _chrome ?? new Gatto.Repl.Render.Chrome.ChromeHandle { Painter = s.Painter, Renderer = s.Renderer };
        if (chrome.Painter is not { Alive: true } || s.Pump is null) return;
        using var hold = TakePanelSlot(s, out var close);
        if (hold is null) return;
        using var gap = s.Pump.PushFocus(wait: false);   //held for the loop's life, so a key between two shows is dropped, never the draft's or the turn's cancel

        bool InFlight() { lock (_ctsLock) return s.TurnCts is not null; }
        //a write that failed is said under its row until that row's next clean toggle, since the session holds the flag and the file is the next launch's
        var failedWrites = new Dictionary<string, string>(StringComparer.Ordinal);
        var armedAtOpen = ArmedToolNames();
        var cursor = 0;
        string? cursorKey = null;
        while (!close.IsCancellationRequested)
        {
            IReadOnlyList<ExtensionView> views = listExtensions?.Invoke() ?? [];
            var shownNames = string.Join('\n', views.Select(v => v.Name));
            IReadOnlyList<SelectOption> Rows() { views = listExtensions?.Invoke() ?? []; return ExtensionsPanel.Extensions(views, s.Glyphs); }
            var options = Rows();
            //the cursor follows its row by key, and a row that left leaves it clamped where it was
            var keyed = cursorKey is null ? -1 : options.ToList().FindIndex(o => o.Key == cursorKey);
            cursor = options.Count == 0 ? 0 : keyed >= 0 ? keyed : Math.Clamp(cursor, 0, options.Count - 1);
            var fields = new PanelFields("extensions", ExtensionToggleKeys, Role: roleName, SearchWhenLong: false, Header: ExtensionsPanel.Header,
                Subtitle: extensionCommands?.RecordNote(),
                //read-only while a turn runs, and the endpoint's file is never turned off, so Space is named on neither
                KeysFor: i => setExtension is null || InFlight() || !ExtensionsPanel.Toggles(views[i]) ? ExtensionCloseKeys : ExtensionToggleKeys,
                Under: new PanelUnder.Sentence(i => failedWrites.GetValueOrDefault(views[i].Name) ?? ExtensionsPanel.Sentence(views[i])),
                OptionsNow: Rows,
                EmptyRows: [new DetailRow(ExtensionsPanel.EmptyLine, Dim: true)],
                FootNote: ExtensionsPanel.FootNote,
                Act: (c, i) =>
                {
                    if (c != ' ' || setExtension is null || !ExtensionsPanel.Toggles(views[i])) return false;
                    var view = views[i];
                    string? line;
                    //the flip and the turn check share the lock every turn sets its token under, so a turn that a letter starts never sees a source go off mid-turn
                    lock (_ctsLock)
                    {
                        if (s.TurnCts is not null) return false;
                        line = setExtension(view.Name, !view.On);
                    }
                    if (line is not null) failedWrites[view.Name] = line;
                    else failedWrites.Remove(view.Name);
                    return true;
                });
            var spec = new SelectSpec([], null, options, FooterHint: null, InitialCursor: cursor, Numbered: false, ControlKeys: [' '],
                //the turn's state repaints Space on or off, and a source that joins or leaves the folder re-enters the panel with its row
                Poll: new PollSpec(Arrived: () => string.Join('\n', (listExtensions?.Invoke() ?? []).Select(v => v.Name)) != shownNames,
                    Row: _ => InFlight() ? "turn" : "rest", Clock: null, Interval: BackgroundPoll,
                    RenderRow: false, ClockFor: scope => new ScopePollClock(scope, close.Token)),
                Close: close.Token, Panel: fields);
            if (close.IsCancellationRequested) break;   //a prompt that took the slot before the first frame closes it as a re-entry would
            var result = new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, chrome, s.Glyphs).ShowPanel(spec, wait: false);
            if (result.Outcome is not SelectOutcome.Arrived a) break;
            cursor = a.Cursor;
            cursorKey = cursor >= 0 && cursor < options.Count ? options[cursor].Key : null;
        }

        //a tool that left or joined the list moves the prefix, which a session that has talked pays for on its next request
        if (ArmedToolNames().SequenceEqual(armedAtOpen, StringComparer.Ordinal)) return;
        lock (s.Gate)
        {
            if (convo.MessagesSnapshot().Any(m => m.Role != "system")) s.Renderer.CommitSystemBetweenBlocks(EffortRereadsLine, transient: true);
            s.Refresh();   //until the server reports a count the footer counts the definitions itself
            s.Painter.Repaint();
        }
    }
}
