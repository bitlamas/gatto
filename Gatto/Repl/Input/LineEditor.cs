using Gatto.Repl.Commands;
using Gatto.Terminal;

namespace Gatto.Repl.Input;

//the editor state a redraw reads, with SelStart/SelEnd as the normalized (anchor, caret) range, both null when no selection is live
public sealed record EditorView(IReadOnlyList<string> Lines, int CursorLine, int CursorCol,
    (int Line, int Col)? SelStart = null, (int Line, int Col)? SelEnd = null,
    bool CaretVisible = true);   //false while Down has selected the status line's background cell

//multiline editing and history over a redraw callback, with width making up/down move by display row of a wrapped line
public sealed class LineEditor(IComposerSource input, History history, Func<int>? width = null,
    Func<IReadOnlyList<SlashCommands.Cmd>>? knownCommands = null)
{
    //the rows Tab completes from, read at each press so a command registered at launch is there. null is the built-in table, for an editor with no session behind it
    private readonly Func<IReadOnlyList<SlashCommands.Cmd>> _known = knownCommands ?? (() => SlashCommands.All);

    private const int MaxConsecutiveReadFailures = 100;

    private List<string> _lines = new() { "" };
    private int _line, _col;

    //the token typed before the first Tab, since the buffer holds a whole command name after that, cleared by HandleKey on any other key
    private string? _completionToken;
    private int _completionCycle;

    //the Alt+V clipboard image paste, null when it isn't wired so the key falls through to the default branch
    public Action? OnPasteImage { get; set; }

    //the start of an [Image #N] placeholder ending exactly at the cursor, so a placeholder elsewhere counts as ordinary text
    private static int? PlaceholderEndingAt(string line, int col)
    {
        if (col <= 0 || col > line.Length || line[col - 1] != ']') return null;
        var open = line.LastIndexOf('[', col - 1);
        if (open < 0) return null;
        var span = line[open..col];
        return PlaceholderShape.IsMatch(span) ? open : null;
    }

    private static readonly System.Text.RegularExpressions.Regex PlaceholderShape =
        new(@"^\[Image #\d+\]$", System.Text.RegularExpressions.RegexOptions.Compiled);

    //type text at the cursor as if the user had, a newline in it splitting the line
    public void InsertAtCursor(string text) => InsertText(text);

    //text typed at the caret in one edit after the prelude a printable key runs, split into lines on LF with the caret left at its end
    private void InsertText(string text)
    {
        _selectedCell = null;
        var replaced = HasComposerSelection;
        if (replaced) { var (s, e) = SelRange()!.Value; CutRange(s, e); }
        if (_chords is not null && _chords.Armed != Chord.None)
        {
            _chords.Disarm();
            _onHintChanged?.Invoke();
        }
        _completionToken = null;
        if (text.Length > 0) Splice(text);
        if (replaced) Prune();   //after the insert, so a token being inserted is in the buffer and keeps its text
    }

    private void Splice(string text)
    {
        var parts = text.Split('\n');
        var tail = _lines[_line][_col..];
        _lines[_line] = _lines[_line][.._col] + parts[0];
        for (var i = 1; i < parts.Length; i++) _lines.Insert(_line + i, parts[i]);
        _line += parts.Length - 1;
        _col = _lines[_line].Length;
        _lines[_line] += tail;
    }
    //the queue pull: every queued message in order and the queue emptied in the same call, so a pull can't half-happen
    private Func<IReadOnlyList<string>>? _pullQueue;

    //the Esc·Esc clear and Ctrl+C·Ctrl+C quit chords live in the session, so an armed chord survives a submit
    private ArmedChord? _chords;
    private Action? _onQuit;
    private Action? _onHintChanged;
    //the fixed end of the composer selection range, with the caret as the moving end and null meaning nothing is selected
    private (int Line, int Col)? _selAnchor;
    private Action<string>? _onCopyText;
    private Action? _onComposerSelectionSet;

    //true while a composer selection is live, and the cancel sink must not read it (Esc already reaches the editor's own deselect)
    public bool HasComposerSelection => _selAnchor is not null;

    //the background cells that are on, left to right, asked when Down would select one and at each key while one is selected
    private Func<IReadOnlyList<StatusCell>>? _cells;
    private Action<StatusCell>? _openCell;

    //the cell Down or an arrow moved the selection to, the draft kept and the caret gone, null in the composer. written and read on the editor's thread
    private StatusCell? _selectedCell;
    public StatusCell? SelectedCell => _selectedCell;

    //the wait for more of a burst once nothing is pending, longer than the gaps between the batches of one paste and shorter than the gap between typed keys
    private const int SettleMs = 10;

    //the input that ended a burst, run next and kept across a submit so a key typed right behind Enter is not lost
    private ComposerInput? _held;

    //a burst over either bound stands in the buffer as one token, and its text goes out at submit
    private const int PasteLines = 4;
    private const int PasteChars = 1000;

    //each token's text by its number, kept for the editor's life and read and written on the editor's thread only
    private readonly Dictionary<int, (string Token, string Text)> _pastes = [];
    private int _pasteCount;

    //the number of the newest token while its hint stands, 0 for none since numbers start at 1, written here and read by the status refresh on another thread
    private volatile int _hintPaste;

    //the top rule's hint while pasting the newest paste again would expand it, null otherwise
    public string? PasteAgainHint => _hintPaste != 0 ? "paste again to expand" : null;

    private static readonly System.Text.RegularExpressions.Regex PasteToken =
        new(@"\[Pasted text #(\d+) \+\d+ lines?\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsLong(string text) =>
        text.Length > PasteChars || text.Count(c => c == '\n') + 1 > PasteLines;

    //a new token for the text, stored under the next number
    private string NewToken(string text)
    {
        var n = ++_pasteCount;
        var lines = text.Count(c => c == '\n') + 1;
        var token = $"[Pasted text #{n} +{lines} {(lines == 1 ? "line" : "lines")}]";
        _pastes[n] = (token, text);
        return token;
    }

    //whole text entering the composer stands over either bound as one token with no hint, and a text a stored token already holds takes that token again
    private string Collapse(string text)
    {
        if (!IsLong(text)) return text;
        foreach (var p in _pastes.Values) if (p.Text == text) return p.Token;
        return NewToken(text);
    }

    //each stored token in the text becomes its text in one pass, so a stored text that itself holds a token string goes out as it was pasted
    private string Expand(string text) => _pastes.Count == 0 ? text : PasteToken.Replace(text, m =>
        int.TryParse(m.Groups[1].ValueSpan, out var n) && _pastes.TryGetValue(n, out var p) && p.Token == m.Value
            ? p.Text : m.Value);

    //the stored tokens on a line as column spans, while a typed token string with nothing stored stays plain text
    private List<(int Start, int End)> Spans(int line)
    {
        var spans = new List<(int Start, int End)>();
        if (_pastes.Count == 0) return spans;
        foreach (System.Text.RegularExpressions.Match m in PasteToken.Matches(_lines[line]))
            if (int.TryParse(m.Groups[1].ValueSpan, out var n) && _pastes.TryGetValue(n, out var p) && p.Token == m.Value)
                spans.Add((m.Index, m.Index + m.Length));
        return spans;
    }

    private (int Start, int End)? Inside(int line, int col)
    {
        foreach (var s in Spans(line)) if (s.Start < col && col < s.End) return s;
        return null;
    }

    private (int Start, int End)? EndingAt(int line, int col)
    {
        foreach (var s in Spans(line)) if (s.End == col) return s;
        return null;
    }

    private (int Start, int End)? StartingAt(int line, int col)
    {
        foreach (var s in Spans(line)) if (s.Start == col) return s;
        return null;
    }

    //a token is removed whole, the caret left where it began
    private void RemoveSpan((int Start, int End) t)
    {
        _lines[_line] = _lines[_line].Remove(t.Start, t.End - t.Start);
        _col = t.Start;
    }

    //an entry goes once its token is in neither the buffer nor the draft a history walk keeps, so a removed token never comes back
    private void Prune()
    {
        if (_pastes.Count == 0) return;
        var buffer = string.Join("\n", _lines);
        var draft = history.Draft ?? "";
        foreach (var (n, p) in _pastes.ToList())
            if (!buffer.Contains(p.Token, StringComparison.Ordinal) && !draft.Contains(p.Token, StringComparison.Ordinal))
                _pastes.Remove(n);
    }

    //blocks until submit and repaints on every buffer or cursor change, with an up-arrow pull from the queue replacing the composer
    public string Read(Action<EditorView> redraw, string? initial = null,
        Func<IReadOnlyList<string>>? pullQueue = null, ArmedChord? chords = null, Action? onQuit = null,
        Action? onHintChanged = null,
        Action<string>? onCopyText = null, Action? onComposerSelectionSet = null,
        Func<IReadOnlyList<StatusCell>>? cells = null, Action<StatusCell>? openCell = null)
    {
        _pullQueue = pullQueue;
        _cells = cells;
        _openCell = openCell;
        _selectedCell = null;
        _chords = chords;
        _onQuit = onQuit;
        _onHintChanged = onHintChanged;
        _onCopyText = onCopyText;
        _onComposerSelectionSet = onComposerSelectionSet;
        _selAnchor = null;
        //a read starts with no completion cycle, since this block re-seeds the buffer and a token left from the old text would be stale
        _completionToken = null;
        _lines = string.IsNullOrEmpty(initial)
            ? new List<string> { "" }
            : new List<string>(Collapse(initial).Split('\n'));
        if (_lines.Count == 0) _lines.Add("");
        _line = _lines.Count - 1;
        _col = _lines[_line].Length;
        Paint(redraw);
        var readFailures = 0;
        while (true)
        {
            ComposerInput ev;
            if (_held is { } held) { ev = held; _held = null; }
            else
            {
                try { ev = input.Read(); readFailures = 0; }
                catch (Exception)
                {
                    //skip a failed read and keep editing, and a source that fails every time escapes to the app backstop instead of spinning
                    if (++readFailures >= MaxConsecutiveReadFailures) throw;
                    continue;
                }
            }

            if (ev is ComposerInput.Key(var k))
            {
                //a text key with more input behind it starts a burst, which lands as one edit and one paint, and every key takes the sample
                var pending = Pending();
                if (IsTextKey(k) && pending)
                {
                    var text = Gather(k, out var keys, out _held, out var fault);
                    if (keys > 1) LandBurst(text, redraw);
                    else
                    {
                        ClearHint();
                        if (Run(k) is { } typed) return typed;   //a lone key with only a gesture or a chord behind it is typed
                        Paint(redraw);
                    }
                    if (fault is not null && ++readFailures >= MaxConsecutiveReadFailures)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
                    continue;
                }
                //a host that passes Ctrl+V through makes the key expand the hinted paste, as pasting again does
                if (IsCtrlV(k) && TryExpand(null)) { Paint(redraw); ClearHint(); continue; }
                ClearHint();
                if (Run(k) is { } submitted) return submitted;
            }
            else
            {
                ClearHint();
                if (ev is ComposerInput.OpenBackground open)
                {
                    //a press on a cell opens it at once, with no selection step, and the open says its own failure
                    _selectedCell = null;
                    _openCell?.Invoke(open.Watch ? StatusCell.Watch : StatusCell.Shells);
                }
                else if (ev is ComposerInput.Select sel)
                {
                    //the gesture arrives already resolved against a layout snapshot, so this thread only sets the selection and does no layout work
                    if (sel.Kind == ComposerGesture.Begin) BeginComposerSelect(sel.Line, sel.Col);
                    else if (sel.Kind == ComposerGesture.Extend) ExtendComposerSelect(sel.Line, sel.Col);
                    else ClearComposerSelection();
                }
                else if (ev is ComposerInput.Insert handedBack)
                {
                    //a refused message comes back whole at the caret, a long one as a token
                    try { InsertText(Collapse(handedBack.Text)); }
                    catch (Exception) { }   //exotic editor state, as a burst would be
                }
            }
            Paint(redraw);
        }
    }

    //every redraw goes through here so a paint fault reaches the app backstop, while a dead key source stays the pump-death signal
    private void Paint(Action<EditorView> redraw)
    {
        try { redraw(View()); }
        catch (ComposerPaintException) { throw; }               //already tagged, so it's rethrown as is
        catch (Exception ex) { throw new ComposerPaintException(ex); }
    }

    //a key handled as typed, where an exotic key state is ignored
    private string? Run(ConsoleKeyInfo k)
    {
        try { return Handle(k); }
        catch (Exception) { return null; }
    }

    //a peek that throws counts as nothing pending
    private bool Pending()
    {
        try { return input.KeyAvailable; }
        catch (Exception) { return false; }
    }

    //a key a paste can carry: a character with Control and Alt both held or both not (AltGr is the pair), a bare Enter or a bare Tab
    private static bool IsTextKey(ConsoleKeyInfo k)
    {
        if (k.Key is ConsoleKey.Enter or ConsoleKey.Tab) return k.Modifiers == 0;
        var ctrl = k.Modifiers.HasFlag(ConsoleModifiers.Control);
        return k.KeyChar >= ' ' && ctrl == k.Modifiers.HasFlag(ConsoleModifiers.Alt);
    }

    //text keys read without a paint until the input runs dry past the settle wait, the first other input handed back to run next and a failed read ending it
    private string Gather(ConsoleKeyInfo first, out int keys, out ComposerInput? next, out Exception? fault)
    {
        var sb = new System.Text.StringBuilder();
        Append(sb, first);
        keys = 1;
        next = null;
        fault = null;
        while (true)
        {
            ComposerInput? ev;
            try
            {
                if (Pending()) ev = input.Read();
                else if (!input.TryRead(SettleMs, out ev)) break;
            }
            catch (Exception ex) { fault = ex; break; }
            if (ev is ComposerInput.Key(var k) && IsTextKey(k)) { Append(sb, k); keys++; continue; }
            next = ev;
            break;
        }
        return sb.ToString();
    }

    private static void Append(System.Text.StringBuilder sb, ConsoleKeyInfo k) =>
        sb.Append(k.Key switch { ConsoleKey.Enter => '\n', ConsoleKey.Tab => '\t', _ => k.KeyChar });

    //a burst goes in verbatim, a backslash before a newline included, and the newline that ends it is dropped so a paste never submits
    private void LandBurst(string text, Action<EditorView> redraw)
    {
        if (text.EndsWith('\n')) text = text[..^1];
        if (TryExpand(text)) { Paint(redraw); ClearHint(); return; }
        ClearHint();
        var hint = 0;
        try
        {
            if (IsLong(text)) { var token = NewToken(text); hint = _pasteCount; InsertText(token); }
            else InsertText(text);
        }
        catch (Exception) { }   //exotic editor state, the burst is dropped as a key would be
        Paint(redraw);
        //the hint is set after the composer paint, so no frame shows it over the composer the paste replaced
        if (hint != 0) { _hintPaste = hint; _onHintChanged?.Invoke(); }
    }

    //the newest paste pasted again, or a null text for a Ctrl+V key, with the caret at its token's end replaces the token by its text, and the entry goes
    private bool TryExpand(string? text)
    {
        if (_hintPaste == 0 || HasComposerSelection || !_pastes.TryGetValue(_hintPaste, out var p)) return false;
        if (text is not null && text != p.Text) return false;
        if (EndingAt(_line, _col) is not { } t || _lines[_line][t.Start..t.End] != p.Token) return false;
        try
        {
            _pastes.Remove(_hintPaste);
            RemoveSpan(t);
            InsertText(p.Text);
        }
        catch (Exception) { }   //exotic editor state, as a burst would be
        return true;
    }

    private void ClearHint()
    {
        if (_hintPaste == 0) return;
        _hintPaste = 0;
        _onHintChanged?.Invoke();
    }

    private static bool IsCtrlV(ConsoleKeyInfo k) =>
        k.Key == ConsoleKey.V && k.Modifiers.HasFlag(ConsoleModifiers.Control) && !k.Modifiers.HasFlag(ConsoleModifiers.Alt);

    private string? Handle(ConsoleKeyInfo k)
    {
        //on a selected cell Enter or Space opens it, the arrows step between cells, Up or Esc gives the caret back, any other key goes on to the composer
        if (_selectedCell is { } selected)
        {
            _selectedCell = null;
            var cells = _cells?.Invoke() ?? [];
            var at = IndexOf(cells, selected);
            if (at >= 0 && k.Modifiers == 0)
            {
                if (k.Key is ConsoleKey.Enter or ConsoleKey.Spacebar) { _openCell?.Invoke(selected); return null; }
                if (k.Key is ConsoleKey.UpArrow or ConsoleKey.Escape) return null;
                if (k.Key == ConsoleKey.LeftArrow) { _selectedCell = cells[Math.Max(0, at - 1)]; return null; }
                if (k.Key == ConsoleKey.RightArrow) { _selectedCell = cells[Math.Min(cells.Count - 1, at + 1)]; return null; }
            }
        }

        //a live selection is consumed by the next edit, and a plain Left/Right collapses to the near edge without falling through to Move
        if (HasComposerSelection && !IsShiftArrow(k))
        {
            if (k.Key == ConsoleKey.Backspace || k.Key == ConsoleKey.Delete)
            { var (s, e) = SelRange()!.Value; DeleteRange(s, e); return null; }
            if (IsCtrlC(k)) { _onCopyText?.Invoke(TextOfRange()); return null; }   //copy leaves the selection in place
            //plain Left/Right collapse to the near edge and stop, with no fall-through to Move
            if (k.Key == ConsoleKey.LeftArrow && !k.Modifiers.HasFlag(ConsoleModifiers.Control))
            { var (s, _) = SelRange()!.Value; _line = s.Line; _col = s.Col; _selAnchor = null; return null; }
            if (k.Key == ConsoleKey.RightArrow && !k.Modifiers.HasFlag(ConsoleModifiers.Control))
            { var (_, e) = SelRange()!.Value; _line = e.Line; _col = e.Col; _selAnchor = null; return null; }
            if (k.KeyChar >= ' ' && !k.Modifiers.HasFlag(ConsoleModifiers.Control))
            { var (s, e) = SelRange()!.Value; DeleteRange(s, e); }    //delete the range, then fall through to insert the key
            else if (k.Key is not ConsoleKey.A)   //the Esc and move keys deselect here and fall through to their own handling
                _selAnchor = null;
        }

        //any key but Esc or Ctrl+C disarms a pending chord, with a repaint only when one was armed
        if (_chords is not null && !IsChordKey(k) && _chords.Armed != Chord.None)
        {
            _chords.Disarm();
            _onHintChanged?.Invoke();
        }

        //the cycle survives consecutive Tab presses and nothing else, since a stale token would complete a command the user never started
        if (_completionToken is not null && k.Key != ConsoleKey.Tab) _completionToken = null;

        switch (k.Key)
        {
            case ConsoleKey.Enter when k.Modifiers.HasFlag(ConsoleModifiers.Shift):
                SplitLine();
                return null;
            case ConsoleKey.Enter when _col > 0 && _lines[_line][_col - 1] == '\\':
                _lines[_line] = _lines[_line].Remove(_col - 1, 1);
                _col--;
                SplitLine();
                return null;
            case ConsoleKey.Enter:
                return Submit();

            //these Ctrl+arrow cases must come before the plain arrows, since a plain case with no when guard would swallow them
            case ConsoleKey.LeftArrow when k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                           && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                if (_col > 0)
                {
                    var s = _lines[_line]; var i = _col;
                    while (i > 0 && s[i - 1] == ' ') i--;      //skip spaces first, matching DeleteWordBack's boundary
                    while (i > 0 && s[i - 1] != ' ') i--;      //then back to the start of the word
                    _col = Inside(_line, i)?.Start ?? i;
                }
                else if (_line > 0) { _line--; _col = _lines[_line].Length; }
                return null;
            case ConsoleKey.RightArrow when k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                            && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                if (_col < _lines[_line].Length)
                {
                    var s = _lines[_line]; var i = _col; var n = s.Length;
                    while (i < n && s[i] == ' ') i++;
                    while (i < n && s[i] != ' ') i++;          //then to the end of the word
                    _col = Inside(_line, i)?.End ?? i;
                }
                else if (_line < _lines.Count - 1) { _line++; _col = 0; }
                return null;

            //arm the anchor at the caret on the first press, then move through MoveLeft/MoveRight so the two paths can't drift apart
            case ConsoleKey.LeftArrow when k.Modifiers.HasFlag(ConsoleModifiers.Shift)
                                           && !k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                           && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                ArmSelectionAnchor();
                MoveLeft();
                return null;
            case ConsoleKey.RightArrow when k.Modifiers.HasFlag(ConsoleModifiers.Shift)
                                            && !k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                            && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                ArmSelectionAnchor();
                MoveRight();
                return null;

            case ConsoleKey.LeftArrow:
                MoveLeft();
                return null;
            case ConsoleKey.RightArrow:
                MoveRight();
                return null;
            case ConsoleKey.Home:
                _col = 0;
                return null;
            case ConsoleKey.End:
                _col = _lines[_line].Length;
                return null;

            //up/down move by display row of a wrapped line, so history recall only fires at the top or bottom row
            case ConsoleKey.UpArrow:
                MoveDisplayRow(up: true);
                return null;
            case ConsoleKey.DownArrow:
                MoveDisplayRow(up: false);
                return null;

            case ConsoleKey.Backspace:
                //backspace over a paste token or an image placeholder removes it whole, a half-deleted "[Image #7" would still look like an attachment
                if (EndingAt(_line, _col) is { } token) RemoveSpan(token);
                else if (PlaceholderEndingAt(_lines[_line], _col) is int start)
                {
                    _lines[_line] = _lines[_line].Remove(start, _col - start);
                    _col = start;
                }
                else if (_col > 0)
                {
                    _lines[_line] = _lines[_line].Remove(_col - 1, 1);
                    _col--;
                }
                else if (_line > 0)
                {
                    int junction = _lines[_line - 1].Length;
                    _lines[_line - 1] += _lines[_line];
                    _lines.RemoveAt(_line);
                    _line--;
                    _col = junction;
                }
                Prune();
                return null;
            case ConsoleKey.Delete:
                if (StartingAt(_line, _col) is { } ahead) RemoveSpan(ahead);
                else if (_col < _lines[_line].Length)
                    _lines[_line] = _lines[_line].Remove(_col, 1);
                else if (_line < _lines.Count - 1)
                {
                    _lines[_line] += _lines[_line + 1];
                    _lines.RemoveAt(_line + 1);
                }
                Prune();
                return null;

            //an AltGr-composed character arrives as Ctrl+Alt, so it must insert rather than fire the chord
            case ConsoleKey.U when k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                   && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                _lines = new List<string> { "" };
                _line = 0;
                _col = 0;
                Prune();
                return null;
            case ConsoleKey.W when k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                   && !k.Modifiers.HasFlag(ConsoleModifiers.Alt):
                DeleteWordBack();
                Prune();
                return null;

            //select the whole buffer, anchor at the start and caret at the end, only when the composer holds something
            case ConsoleKey.A when k.Modifiers.HasFlag(ConsoleModifiers.Control)
                                   && !k.Modifiers.HasFlag(ConsoleModifiers.Alt) && !IsEmpty:
                _selAnchor = (0, 0);
                _line = _lines.Count - 1; _col = _lines[_line].Length;
                _onComposerSelectionSet?.Invoke();
                return null;

            //a non-empty composer arms on the first Esc press and clears on the second within the window
            case ConsoleKey.Escape when _chords is not null && !IsEmpty:
                if (_chords.Fire(Chord.ClearComposer, Environment.TickCount64))
                {
                    _lines = new List<string> { "" };
                    _line = 0;
                    _col = 0;
                    Prune();
                }
                _onHintChanged?.Invoke();
                return null;

            //the first Ctrl+C on an empty composer arms and hints, the second quits, and it does nothing while the composer holds text
            case ConsoleKey.C when IsCtrlC(k) && _chords is not null && IsEmpty:
                if (_chords.Fire(Chord.Quit, Environment.TickCount64)) _onQuit?.Invoke();
                _onHintChanged?.Invoke();
                return null;

            //this case must precede default, since Alt+V arrives with a printable KeyChar and default would type a v
            case ConsoleKey.V when IsAltOnly(k) && OnPasteImage is not null:
                OnPasteImage.Invoke();
                return null;

            //bare Tab only, since Shift+Tab is wild mode and never reaches this switch
            case ConsoleKey.Tab when k.Modifiers == 0:
                if (_completionToken is null)
                {
                    var fresh = CommandHint.For(_lines, _line, _col, _known());
                    if (!fresh.Any) return null;      //no candidates, so Tab stays the no-op it has always been
                    _completionToken = fresh.Token;
                    _completionCycle = 0;
                }
                else _completionCycle++;

                var cycle = CommandHint.For(new[] { _completionToken }, 0, _completionToken.Length, _known());
                if (!cycle.Any) { _completionToken = null; return null; }
                _lines[_line] = cycle.Completion(_completionCycle);
                _col = _lines[_line].Length;
                return null;

            default:
                if (k.KeyChar >= ' ')
                {
                    _lines[_line] = _lines[_line].Insert(_col, k.KeyChar.ToString());
                    _col++;
                }
                return null;
        }
    }

    private void SplitLine()
    {
        string cur = _lines[_line];
        string head = cur.Substring(0, _col);
        string tail = cur.Substring(_col);
        _lines[_line] = head;
        _lines.Insert(_line + 1, tail);
        _line++;
        _col = 0;
    }

    //the message goes out with every token replaced by its text, so the history, the queue and the request all hold what was pasted
    private string Submit()
    {
        var sent = Expand(string.Join("\n", _lines));
        if (sent.Trim().Length > 0) history.Record(sent);
        _pastes.Clear();
        return sent;
    }

    //a token is stepped over whole, so the caret never stands inside one
    private void MoveLeft()
    {
        if (EndingAt(_line, _col) is { } t) _col = t.Start;
        else if (_col > 0) _col--;
        else if (_line > 0) { _line--; _col = _lines[_line].Length; }
    }

    private void MoveRight()
    {
        if (StartingAt(_line, _col) is { } t) _col = t.End;
        else if (_col < _lines[_line].Length) _col++;
        else if (_line < _lines.Count - 1) { _line++; _col = 0; }
    }

    //arm the anchor at the current caret when nothing is live and the composer has text, so an empty range never fires the cross-clear
    private void ArmSelectionAnchor()
    {
        if (_selAnchor is null && !IsEmpty)
        {
            _selAnchor = (_line, _col);
            _onComposerSelectionSet?.Invoke();
        }
    }

    //the live selection in document order, since the anchor may sit before or after the caret
    private ((int Line, int Col) Start, (int Line, int Col) End)? SelRange()
    {
        if (_selAnchor is not { } a) return null;
        (int Line, int Col) caret = (_line, _col);
        var (s, e) = Before(a, caret) ? (a, caret) : (caret, a);
        //an end inside a token widens to its edge, so a selection that covers part of one covers all of it
        if (Inside(s.Line, s.Col) is { } ts) s = (s.Line, ts.Start);
        if (Inside(e.Line, e.Col) is { } te) e = (e.Line, te.End);
        return (s, e);
    }

    private static bool Before((int Line, int Col) x, (int Line, int Col) y) =>
        x.Line < y.Line || (x.Line == y.Line && x.Col <= y.Col);

    //splice the buffer between s and e, which must be in document order, and leave the caret at s
    private void CutRange((int Line, int Col) s, (int Line, int Col) e)
    {
        var head = _lines[s.Line][..s.Col];
        var tail = _lines[e.Line][e.Col..];
        var joined = head + tail;
        _lines.RemoveRange(s.Line, e.Line - s.Line + 1);
        _lines.Insert(s.Line, joined);
        _line = s.Line; _col = s.Col;
        _selAnchor = null;
    }

    private void DeleteRange((int Line, int Col) s, (int Line, int Col) e)
    {
        CutRange(s, e);
        Prune();
    }

    //the selected text for a copy with each token expanded, the text that would be sent, and an empty string when nothing is selected
    private string TextOfRange()
    {
        if (SelRange() is not { } r) return "";
        if (r.Start.Line == r.End.Line) return Expand(_lines[r.Start.Line][r.Start.Col..r.End.Col]);
        var sb = new System.Text.StringBuilder();
        sb.Append(_lines[r.Start.Line][r.Start.Col..]);
        for (var li = r.Start.Line + 1; li < r.End.Line; li++) { sb.Append('\n'); sb.Append(_lines[li]); }
        sb.Append('\n'); sb.Append(_lines[r.End.Line][..r.End.Col]);
        return Expand(sb.ToString());
    }

    //the composer-selection extend gesture, which the range-consume block above must never treat as a consume key
    private static bool IsShiftArrow(ConsoleKeyInfo k) =>
        k.Modifiers.HasFlag(ConsoleModifiers.Shift) && !k.Modifiers.HasFlag(ConsoleModifiers.Control)
        && !k.Modifiers.HasFlag(ConsoleModifiers.Alt)
        && k.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.UpArrow or ConsoleKey.DownArrow;

    private int ClampLine(int line) => Math.Clamp(line, 0, _lines.Count - 1);

    private int ClampCol(int line, int col) => Math.Clamp(col, 0, _lines[ClampLine(line)].Length);

    //set the anchor and the caret there, clamped so a stale gesture can't index out of range, a click inside a token landing on its nearer edge
    public void BeginComposerSelect(int line, int col)
    {
        var clampedLine = ClampLine(line);
        var c = ClampCol(clampedLine, col);
        if (Inside(clampedLine, c) is { } t) c = c - t.Start <= t.End - c ? t.Start : t.End;
        _selAnchor = (clampedLine, c);
        _line = clampedLine; _col = c;
        _onComposerSelectionSet?.Invoke();
    }

    //move the caret to a clamped position with the anchor armed at the old caret if none is live, a head inside a token going to its far edge
    public void ExtendComposerSelect(int line, int col)
    {
        if (_selAnchor is null) _selAnchor = (_line, _col);
        _line = ClampLine(line); _col = ClampCol(_line, col);
        if (Inside(_line, _col) is { } t) _col = Before(_selAnchor.Value, (_line, t.Start)) ? t.End : t.Start;
    }

    //drop the live selection, called from the gesture drain so the pump thread never writes the anchor itself
    public void ClearComposerSelection() => _selAnchor = null;

    //test-only seams: internal members the tests drive the selection with (internal only, visible to the test project)

    internal void SeedForTest(string joined)
    {
        _lines = string.IsNullOrEmpty(joined) ? new List<string> { "" } : new List<string>(joined.Split('\n'));
        if (_lines.Count == 0) _lines.Add("");
        _line = _lines.Count - 1;
        _col = _lines[_line].Length;
    }

    internal void SetComposerSelectionForTest((int Line, int Col) anchor, (int Line, int Col) caret)
    {
        _selAnchor = anchor;
        _line = caret.Line; _col = caret.Col;
    }

    internal bool HasComposerSelectionForTest => HasComposerSelection;

    internal IReadOnlyList<string> LinesForTest => _lines;

    internal string? HandleForTest(ConsoleKeyInfo k, Action<string>? onCopyText = null)
    {
        if (onCopyText is not null) _onCopyText = onCopyText;
        return Handle(k);
    }

    //move one display row, holding the cell column, and recall history at the top or bottom row
    private void MoveDisplayRow(bool up)
    {
        var w = width?.Invoke() ?? 0;
        var budget = w > 3 ? w - 3 : 0;   //the same budget InputFrame.Compose gives the composer, width minus 3
        if (budget <= 0)
        {
            if (up) { if (_line > 0) { _line--; ClampCol(); } else if (!TryPullQueue()) PullHistory(older: true); }
            else { if (_line < _lines.Count - 1) { _line++; ClampCol(); } else SelectCellOrRecall(); }
            LeaveToken(up);
            return;
        }

        //the composer's own layout, so a tab moves the caret by the cells it draws and a row above or below may belong to the next line
        var layout = new ComposerLayout(_lines, w);
        var (row, cell) = layout.PositionToCell(_line, _col);
        if (up)
        {
            if (row > 0) (_line, _col) = layout.ComposerCellToPosition(row - 1, cell);
            else if (!TryPullQueue()) PullHistory(older: true);       //at the top display row, pull the queue first and recall history only if nothing was queued
        }
        else
        {
            if (row < layout.RowCount - 1) (_line, _col) = layout.ComposerCellToPosition(row + 1, cell);
            else SelectCellOrRecall();                               //the bottom display row recalls newer history, or the draft, or selects the cell
        }
        LeaveToken(up);
    }

    //a row move that lands inside a token goes on to its start going up and its end going down, so a wrapped token never sends the caret back
    private void LeaveToken(bool up)
    {
        if (Inside(_line, _col) is { } t) _col = up ? t.Start : t.End;
    }

    //the drawn column nearest the desired cell without overshooting, called by ComposerLayout, which maps it back to a source column
    internal static int ColAtSegCell(IReadOnlyList<WrapSeg> segs, int segIndex, int targetCell)
    {
        var start = 0;
        for (var i = 0; i < segIndex && i < segs.Count; i++) start += segs[i].SourceChars;
        var cells = 0; var chars = 0;
        foreach (var rune in segs[segIndex].Text.EnumerateRunes())
        {
            var rw = UnicodeWidth.OfRune(rune);
            if (cells + rw > targetCell) break;
            cells += rw; chars += rune.Utf16SequenceLength;
        }
        var col = start + chars;
        //cap the column below a row boundary, since MapCursor attributes the boundary to the lower row and an up-arrow would bounce back down
        if (segIndex < segs.Count - 1) col = System.Math.Min(col, start + segs[segIndex].SourceChars - 1);
        return col;
    }

    //the bottom row recalls first, and selects the leftmost background cell only when nothing was recalled and a cell is on, it never opens the panel
    private void SelectCellOrRecall()
    {
        if (!PullHistory(older: false) && _cells?.Invoke() is { Count: > 0 } cells) _selectedCell = cells[0];
    }

    //a cell's place among the cells on, -1 when it left since the selection
    private static int IndexOf(IReadOnlyList<StatusCell> cells, StatusCell cell)
    {
        for (var i = 0; i < cells.Count; i++)
            if (cells[i] == cell) return i;
        return -1;
    }

    private bool PullHistory(bool older)
    {
        var text = older ? history.Older(string.Join("\n", _lines)) : history.Newer();
        if (text is null) return false;
        //an entry is whole text entering, while the draft Down brings back at the end of a walk is the message being written and returns as it was
        if (history.Walking) text = Collapse(text);
        _lines = new List<string>(text.Split('\n'));
        if (_lines.Count == 0) _lines.Add("");
        _line = _lines.Count - 1;
        _col = _lines[_line].Length;
        return true;
    }

    private void DeleteWordBack()
    {
        if (EndingAt(_line, _col) is { } t) { RemoveSpan(t); return; }
        string cur = _lines[_line];
        int i = _col;
        while (i > 0 && cur[i - 1] == ' ') i--;       //back over the spaces before the word
        while (i > 0 && cur[i - 1] != ' ') i--;       //then back over the word itself
        i = Inside(_line, i)?.Start ?? i;             //a word that starts inside a token takes the token with it
        _lines[_line] = cur.Remove(i, _col - i);
        _col = i;
    }

    //the composer holds nothing, one empty logical line, defined once for every chord rung that asks
    private bool IsEmpty => _lines.Count == 1 && _lines[0].Length == 0;

    //a real Alt chord holds Alt without Control, which is how it differs from an AltGr character (AltGr is Ctrl+Alt)
    private static bool IsAltOnly(ConsoleKeyInfo k) =>
        k.Modifiers.HasFlag(ConsoleModifiers.Alt) && !k.Modifiers.HasFlag(ConsoleModifiers.Control);

    //the pump's Ctrl+C, with AltGr (Ctrl+Alt) excluded so a composed character still inserts
    private static bool IsCtrlC(ConsoleKeyInfo k) =>
        k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control)
        && !k.Modifiers.HasFlag(ConsoleModifiers.Alt);

    //the keys that take part in a two-press chord, so they must not disarm a pending arm
    private static bool IsChordKey(ConsoleKeyInfo k) => k.Key == ConsoleKey.Escape || IsCtrlC(k);

    //pull the whole queue into the buffer ahead of the typed text, and return false when nothing was queued so history recall runs
    private bool TryPullQueue()
    {
        if (_pullQueue?.Invoke() is not { Count: > 0 } queued) return false;

        var typed = string.Join("\n", _lines);
        var pulled = string.Join("\n\n", queued.Select(Collapse));   //each queued message stands alone, so the typed text and short messages stay text
        var whole = typed.Length == 0 ? pulled : pulled + "\n\n" + typed;

        _lines = [.. whole.Split('\n')];
        _line = _lines.Count - 1;
        _col = _lines[^1].Length;
        _selAnchor = null;
        return true;
    }

    private void ClampCol() => _col = Math.Min(_col, _lines[_line].Length);

    private EditorView View()
    {
        var r = SelRange();
        return new(_lines.ToList(), _line, _col, r?.Start, r?.End, CaretVisible: _selectedCell is null);
    }

    //the composer's contents for a caller that has to repaint, since a refusal arrives while the editor sits in Read with no key coming
    public EditorView Snapshot() => View();
}
