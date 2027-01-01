using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Memory;
using Gatto.Core.Session;
using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Terminal;

namespace Gatto.Repl;

//the slash command handlers, Repl members because each reads or changes the session
public sealed partial class Repl
{
    //the /context rows at a width, built from what the last request sent, so the composer thread may build them mid-turn
    internal async Task<IReadOnlyList<ContextReport.Row>?> ContextRowsAsync(int width, Theme theme, CancellationToken ct) =>
        await ContextFiguresAsync(ct) is { } figures ? ContextReport.Rows(figures, width, theme, _glyphs) : null;

    //the figures alone, width-free, for a screen that is drawn again at each width
    private async Task<ContextFigures?> ContextFiguresAsync(CancellationToken ct) =>
        contextInputs is null ? null : await ContextCount.BuildAsync(Own(contextInputs(_usageState)), tokenCounter, ct) with { Folder = cwd };

    //the text, its parts and its sources of the conversation itself, since a replay sends the recorded ones and not what this launch composed. one with no user message has sent nothing yet, whatever the loop sent for the one before it
    private ContextInputs Own(ContextInputs inputs)
    {
        var held = convo.MessagesSnapshot();
        var (text, baseline) = (held.FirstOrDefault(m => m.Role == "system")?.Content ?? inputs.SystemText, convo.Baseline);
        var own = inputs with { SystemText = text, SystemParts = ContextCount.SystemParts(text, baseline?.Parts) ?? inputs.SystemParts, Sources = baseline?.Sources };
        static bool Turn(ChatMessage m) => m.Role is not ("system" or "assistant");   //a role's opening line is an assistant record no request carried
        if (own.Shape.LastSent is not null && held.Any(Turn)) return own;
        own = own with { Shape = own.Shape with { LastSent = null }, LastTimings = null, LastUsage = null };
        var waiting = Waiting(held, own.Shape.ReasoningHistory, own.Window);
        return waiting.Any(Turn) ? own with { Loaded = waiting } : own;
    }

    //the conversation as the next request will send it, the results an earlier request cut still cut. a further cut is decided when a request goes out
    private IReadOnlyList<ChatMessage> Waiting(IReadOnlyList<ChatMessage> held, ReasoningHistory history, int? window)
    {
        //the note of a resume rides the first message typed, so it is counted as that message
        if (convo.PendingUpdate is { } note) held = [.. held, new ChatMessage("user", "", Update: note)];
        var shaped = ContextBudget.ShapeReasoning(ContextBudget.ShapeUpdates(held), history);
        return ContextBudget.Apply(shaped, window, shaped.Count, _usageState.Ratio, _usageState.ElidedThrough, extend: false).Messages;
    }

    //the figure the footer shows, the server's last count and what was added since, or gatto's estimate while there is none
    private int RequestTokens(IReadOnlyList<ChatMessage> held) => CountedTokens(held) ?? RequestEstimate(held);

    //the server's last count and what was added since, as the next request sends it, so reasoning the model is not sent back is left out
    private int? CountedTokens(IReadOnlyList<ChatMessage> held) =>
        ContextBudget.UsedTokens(ContextBudget.ShapeReasoning(ContextBudget.ShapeUpdates(held), loop.RequestShape.ReasoningHistory), _usageState);

    //the size of the request as it would go out now, the tool definitions in it, which a role switch or a source turned off changes at once
    private int RequestEstimate(IReadOnlyList<ChatMessage> held)
    {
        var shape = loop.RequestShape;
        return (int)ScaledPromptEstimate(ContextBudget.Estimate(Waiting(held, shape.ReasoningHistory, contextBudget)) + ContextBudget.EstimateTools(shape.Tools), _usageState.Ratio);
    }

    internal const string ContextUnavailable = "context figures are unavailable in this session";

    internal const string LocalAllowance = "local models have no allowance";

    internal const string LocalLogin = "endpoint local has no login";

    //the name each requested id was last served under, so the footer draws the provider's name for the model in use and never a child's
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _served = new(StringComparer.Ordinal);

    //the rich loop's any-thread repaint, null until it runs and on the plain face
    private Action? _repaintChrome;

    //the rich loop's user wait, null on the plain face, which has no ticker to stop
    private Action<bool>? _loginWait;

    //a login inside a turn waits on the user in the browser, so the ticker shows its waiting row and the turn clock stops, as for a prompt
    internal void LoginWait(bool open) => _loginWait?.Invoke(open);

    //called from the client's stream on any thread, a rename repaints the footer at once
    internal void SetServedName(string requested, string served)
    {
        if (requested == served) _served.TryRemove(requested, out _);   //an answer under the asked name takes a rename back
        else _served[requested] = served;
        if (requested == modelName) _repaintChrome?.Invoke();
    }

    //what the footer draws: the provider's name once it answered for the chosen id, else the chosen id
    private string ShownModel => _served.TryGetValue(modelName, out var s) ? s : modelName;

    //the footer's model name, for a test that reads it without a frame
    internal string ShownModelForTest => ShownModel;

    //the handshake's own words are the extension's rows, this is the one line after them
    private async Task<SystemLine> LoginLineAsync(CancellationToken ct)
    {
        if (loginNow is null) return noLoginLine ?? LocalLogin;
        try { return "logged in as " + await loginNow(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return "login cancelled"; }
        catch (Exception ex) { return new(TermText.Sanitize(ex.Message), SystemTone.Fail); }
    }

    private SystemLine LogoutLine()
    {
        if (logoutNow is null) return noLoginLine ?? LocalLogin;
        try { return logoutNow(); }
        catch (Exception ex) { return new(TermText.Sanitize(ex.Message), SystemTone.Fail); }
    }

    //the reader-less allowance sentence, the line UsageAnswerAsync returns when there is no reader
    private string NoAllowanceLine => noAllowanceLine ?? LocalAllowance;

    //what /usage answers on either face: a sentence where nothing draws, else the block's figures, read fresh first when asked and a reader can ask the provider
    private async Task<(string? Sentence, UsageFigures? Figures)> UsageAnswerAsync(bool fresh, Action<string> say, CancellationToken ct)
    {
        if (readAllowance is null) return (NoAllowanceLine, null);
        var held = await readAllowance(false, ct);
        if (noAllowanceLine is not null && held.Cost is null) return (noAllowanceLine, null);
        //a reader of each response has nothing to ask the provider, so what it holds is drawn and no read is announced
        if (fresh && noAllowanceLine is null && held.Refreshes)
        {
            say($"{allowanceEndpoint}: reading the allowance{_glyphs.Ellipsis}");
            //a cancelled read stores nothing, so Esc draws the rows read before
            held = await readAllowance(true, ct);
        }
        return (null, new UsageFigures(allowanceEndpoint ?? "", held.Rows, held.ReadAt, held.ResponseAt, held.LastFailure, held.Cost,
            HasReader: noAllowanceLine is null, Local: noAllowanceLine == LocalAllowance));
    }

    //the keys of an open info panel: the page keys and the bare arrows scroll it, Enter closes it, any other key closes it and goes on to the composer
    internal static Func<ConsoleKeyInfo, KeyDisposition> BuildInfoPanelSink(ChromePainter painter, object gate) => k =>
    {
        lock (gate) { if (!painter.State.PanelInfo) return KeyDisposition.PassThrough; }
        switch (k.Key)
        {
            case ConsoleKey.PageUp: painter.ScrollPanel(InfoPanelPage); return KeyDisposition.Consumed;
            case ConsoleKey.PageDown: painter.ScrollPanel(-InfoPanelPage); return KeyDisposition.Consumed;
            case ConsoleKey.UpArrow when k.Modifiers == 0: painter.ScrollPanel(1); return KeyDisposition.Consumed;
            case ConsoleKey.DownArrow when k.Modifiers == 0: painter.ScrollPanel(-1); return KeyDisposition.Consumed;
            case ConsoleKey.Enter: painter.CloseInfoPanel(); return KeyDisposition.Consumed;   //consumed, so an empty composer is never submitted
        }
        //a copy chord is the cancel sink's, it already looked and passed it on
        if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control)) return KeyDisposition.PassThrough;
        painter.CloseInfoPanel();
        return KeyDisposition.PassThrough;
    };

    //rows a PgUp or PgDn moves an info panel by
    private const int InfoPanelPage = 10;

    //opens the answer once its rows are ready, and never after teardown. a fault leaves the composer as it was, the command was read-only
    private static async Task OpenInfoPanelAsync(Task<Func<int, IReadOnlyList<string>>> answer, RichState s, Func<bool> stopped)
    {
        try
        {
            var rows = await answer;
            lock (s.Gate) { if (!stopped()) s.Painter.SetInfoPanel((w, _) => rows(w)); }
        }
        catch (Exception) { }
    }

    //counted once from the last request, each call bounded by the probes' deadline, then drawn again at every width
    private async Task<Func<int, IReadOnlyList<string>>> ContextAnswerAsync(RichState s)
    {
        if (contextInputs is null) return _ => ["  " + ContextUnavailable];
        var figures = await ContextCount.BuildAsync(Own(contextInputs(_usageState)), tokenCounter, CancellationToken.None) with { Folder = cwd };
        return w => [.. ContextReport.Rows(figures, w, s.Theme, _glyphs).Select(r => r.Rendered)];
    }

    //the report the meter holds, with no read of the provider, drawn again at every width
    private async Task<Func<int, IReadOnlyList<string>>> UsagePanelAsync(RichState s)
    {
        var (sentence, figures) = await UsageAnswerAsync(false, _ => { }, CancellationToken.None);
        if (figures is null) return _ => ["  " + sentence];
        return w => [.. UsageReport.Rows(figures, w, s.Theme, _glyphs).Select(r => r.Rendered)];
    }

    internal const string NoBackgroundTasks = "no background tasks";

    //one line per task, running and ended-but-undelivered alike, and no pid, since under the sandbox the child gatto holds is the wrapper
    private IReadOnlyList<string> TasksLines() =>
        [.. (_tasks?.Snapshot ?? []).Select(t => $"{t.Task.Number}  "
            + (t.Gloss is null ? $"running {Gatto.Core.ElapsedText.Of(t.Elapsed)}" : $"ended {_glyphs.Dot} {t.Gloss}, waiting for the model")
            + "  " + TermText.Sanitize(t.Task.Command.Split('\n')[0].Trim()))];

    //the kill acts at once on the composer thread, during a turn too, and reaches no model. a successful kill says nothing, the queue row shows the end at once
    private bool KillNow(string text, RichState s)
    {
        if (!SlashGate.TryMatchCommand(text.Trim(), "/tasks", out var arg)) return false;
        var words = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0 || words[0] != "kill") return false;
        var which = words.Length > 1 ? words[1] : "";
        if (!(int.TryParse(which, out var number) && _tasks?.Kill(number, Gatto.Core.Tools.BackgroundTasks.ByTasks) == true))
            s.Renderer.CommitSystemBetweenBlocks($"no background task {which}", transient: true, SystemTone.Warn);
        return true;
    }

    //the /inbox command acts at once on the composer thread, at rest and during a turn, reaches no model and never enters the queue. its line waits for a streaming block to close
    private bool WatchNow(string text, RichState s, DispatchQueue queue)
    {
        if (!SlashGate.TryMatchCommand(text.Trim(), "/inbox", out var arg)) return false;
        arg = arg.Trim();
        SystemLine line;
        if (arg == "off")
        {
            line = _watch is null ? "no inbox open" : "inbox closed";
            Disarm(s, queue);
        }
        else if (arg.Length == 0 && _watch is { } armed)
        {
            if (armed.Paused) armed.Lift();
            armed.Release();   //the user asking for the inbox is asking for what it holds
            line = $"inbox open: {Shown(armed.Folder)}";
        }
        else line = ArmWatch(arg.Length == 0 ? SeatInbox() : Path.Combine(cwd, arg), hold: false, s, queue);
        s.Renderer.CommitSystemBetweenBlocks(line.Text, tone: line.Tone);
        return true;
    }

    //these forms answer on the composer thread while a turn runs, at rest every one keeps the path and the rows it has today
    private bool SayNow(string text, RichState s)
    {
        bool inFlight;
        lock (_ctsLock) inFlight = s.TurnCts is not null;
        if (!inFlight) return false;
        var trimmed = text.Trim();
        if (SlashGate.TryMatchCommand(trimmed, "/wild", out var wildArg))
        {
            if (wildArg.Length > 0 && wildArg != "always" && wildArg != "never") return false;
            SayWild(wildArg, l => s.Renderer.CommitSystemBetweenBlocks(l.Text, tone: l.Tone), s);
            return true;
        }
        if (trimmed == "/safe")
        {
            SaySafe(l => s.Renderer.CommitSystemBetweenBlocks(l.Text, tone: l.Tone), s);
            return true;
        }
        //a bare /role names the running role, a name to switch to waits in the queue
        if (trimmed == "/role")
        {
            s.Renderer.CommitSystemBetweenBlocks(CommandText.RoleLine(roleName));
            return true;
        }
        //the bare show answers at once, on and off wait in the queue
        if (trimmed == "/sandbox")
        {
            s.Renderer.CommitSystemBetweenBlocks(HandleSandbox("").Text);
            return true;
        }
        if (SlashGate.TryMatchCommand(trimmed, "/model", out var modelArg) && modelArg == QuantArg)
        {
            SayModelQuant(l => s.Renderer.CommitSystemBetweenBlocks(l.Text, tone: l.Tone));
            return true;
        }
        return false;
    }

    //the seat's inbox for the model and role running now
    private string SeatInbox() => SeatInboxFor(cwd, modelName, roleName);

    //gatto\<model>\<role> under the launch's mailbox, the project's or the home's profile, each segment the folder name SeatName gives
    internal static string SeatInboxFor(string cwd, string modelName, string roleName) =>
        Path.Combine(Gatto.Core.Home.GattoFolder.DataFor(cwd), "mailbox", "gatto",
            Gatto.Core.Home.SeatName.Segment(Gatto.Core.Models.ServedModelName.Display(modelName)), Gatto.Core.Home.SeatName.Segment(roleName));

    //the one site that arms a watch, for /inbox, the launch and /new. a failed arm leaves the inbox that was open as it was, and the line says which happened
    private SystemLine ArmWatch(string folder, bool hold, RichState s, DispatchQueue queue)
    {
        try
        {
            var w = Watch.Arm(folder, _watchSink!, row => s.Renderer.CommitSystemBeforeNextReply(row, SystemTone.Warn), hold, inboxPause);
            Disarm(s, queue);
            lock (s.Gate) _watch = w;
            w.Start();
            var held = w.Held;
            return $"inbox open: {Shown(w.Folder)}" + (held > 0 ? $", {Gatto.Core.Plural.Of(held, "letter")} waiting" : "");
        }
        catch (Exception ex) { return new($"inbox not opened: {ex.Message}", SystemTone.Fail); }
    }

    //the name acts at once on the composer thread, at rest and during a turn, and reaches no model. the file is written here only while nothing dispatches, so it never races a turn's own saves
    private bool NameNow(string text, RichState s)
    {
        if (!SlashGate.TryMatchCommand(text.Trim(), "/name", out var arg)) return false;
        string? answer;
        lock (_ctsLock)
        {
            answer = NameCommand(arg, s.Painter.Model, save: !_dispatching);
            if (answer is null && _dispatching) _nameUnsaved = true;
        }
        if (answer is not null) s.Renderer.CommitSystemBetweenBlocks(answer);
        //the tab and the composer read the name now, past the folder latch
        if (sessionName is { } named) s.Painter.AltScreen.Name(TerminalTitle.Named(named));
        s.Refresh();
        return true;
    }

    //a dispatch ended, so a name given during it is written now. a turn's saves already carried it, and a command that saves nothing would otherwise lose it
    private void EndDispatch(RichState s)
    {
        lock (_ctsLock)
        {
            _dispatching = false;
            if (!_nameUnsaved) return;
            _nameUnsaved = false;
            if (sessionName is not null) SaveSession(sessions, s.Painter.Model, convo);   //a /new in the same dispatch dropped the name and wrote no file
        }
    }

    //an inbox as the screen shows it, while the watch and every letter keep the absolute path
    private string Shown(string folder) => ShownFrom(cwd, folder, _glyphs.Ellipsis);

    //a folder inside the project reads from the project folder's name as the footer does, one outside it keeps the profile as ~
    internal static string ShownFrom(string cwd, string folder, string ellipsis)
    {
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        var relative = Path.GetRelativePath(cwd, folder);
        var outside = relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative);
        if (leaf.Length > 0 && !outside)
        {
            var project = ellipsis + Path.DirectorySeparatorChar + leaf;
            return relative == "." ? project : Path.Combine(project, relative);
        }
        string profile;
        try { profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        catch (Exception) { return folder; }
        return HomePath.AbbreviateProfile(folder, profile);
    }

    //the watch goes, and the letters it queued with it, which stay in the folder for the next arm
    private void Disarm(RichState s, DispatchQueue queue)
    {
        lock (s.Gate)
        {
            _watch?.Dispose();
            _watch = null;
            queue.DropWatch();
            s.Painter.State.QueueTexts = queue.Texts();
        }
    }

    //built-ins first, then the registered rows in commit order, then each skill no row takes. every site that reads the command table reads this, so none can disagree
    internal IReadOnlyList<SlashCommands.Cmd> KnownCommands() =>
        [.. SlashCommands.All, .. _commands.Rows.Select(r => new SlashCommands.Cmd(r.Name, r.Args, r.Summary, Source: r.SourceFile)), .. SkillRows()];

    //the refusal for a line typed where no person holds the terminal, read against the built-in and registered rows, so a skill goes on as the text it is
    private string? NoTerminalRefusal(string line) => noTerminal
        ? SlashGate.NoTerminalRefusal(line, [.. SlashCommands.All, .. _commands.Rows.Select(r => new SlashCommands.Cmd(r.Name, r.Args, r.Summary))])
        : null;

    //the table plus the aliases, read by the ghost and Tab alone
    internal IReadOnlyList<SlashCommands.Cmd> CompletingCommands() => SlashAliases.Completing(KnownCommands());

    //a registered handler's answer said through the face's sink. a listing is a panel on the rich face and a table on the plain one, and a throw is its message alone
    private async Task AnswerRegisteredAsync(Gatto.Core.Commands.CommandRow row, string arg, Action<SystemLine> say, RichState? s, CancellationToken appCt)
    {
        Gatto.Core.Commands.CommandAnswer answer;
        var tone = SystemTone.Plain;
        try { answer = await row.Handler(arg, appCt) ?? ""; }
        catch (Exception ex) { (answer, tone) = (ex.Message, SystemTone.Fail); }
        if (answer is not Gatto.Core.Commands.CommandAnswer.List { Value: { } listing })
        {
            SayLines((answer as Gatto.Core.Commands.CommandAnswer.Text)?.Value ?? "", say, tone);   //a null listing reads as empty text, never a throw outside the handler's catch
            return;
        }
        var (drawn, chosen) = s is null ? (false, null) : ShowListing(s, row.Name, listing, appCt);
        if (!drawn)
        {
            foreach (var line in ListingPanel.Plain(row.Name, listing, _glyphs)) say(line);
            return;
        }
        if (chosen is not { } picked) return;
        string text;
        try { text = await listing.Pick(picked) ?? ""; }   //the extension's callback, so its throw is its message as the handler's is
        catch (Exception ex) { (text, tone) = (ex.Message, SystemTone.Fail); }
        SayLines(text, say, tone);
    }

    //one row per line and each line sanitised, since it is an extension's text
    private static void SayLines(string text, Action<SystemLine> say, SystemTone tone)
    {
        foreach (var line in text.Split('\n')) say(new(TermText.Sanitize(line), tone));
    }

    //the listing's one show on the rest path, drawn as /tools draws its panel. not drawn when the face has no live painter or pump, the pick null on Esc
    private (bool Drawn, int? Picked) ShowListing(RichState s, string name, Gatto.Core.Commands.Listing listing, CancellationToken appCt)
    {
        var chrome = _chrome ?? new ChromeHandle { Painter = s.Painter, Renderer = s.Renderer };
        if (chrome.Painter is not { Alive: true } || s.Pump is null) return (false, null);
        var spec = new SelectSpec([], null, ListingPanel.Options(listing), FooterHint: null,
            Cancel: appCt, Panel: ListingPanel.Fields(name, listing, roleName));   //the app's token, so a session that ends never waits on a key here
        try
        {
            var result = new SelectPrompt(s.Surface, s.Theme, new ConsoleKeySource(), s.Pump, chrome, s.Glyphs).ShowPanel(spec);
            return (true, result.Outcome is SelectOutcome.Chosen chosen ? chosen.Index : null);
        }
        catch (OperationCanceledException) when (appCt.IsCancellationRequested) { return (true, null); }   //the session ending closes it as Esc does
    }

    //the registered row a trimmed line names, with its argument text, or null when the first token is not a registered name
    private (Gatto.Core.Commands.CommandRow Row, string Arg)? MatchRegistered(string trimmed)
    {
        if (_commands.TryGet(SlashGate.FirstToken(trimmed), out var row) && SlashGate.TryMatchCommand(trimmed, row.Name, out var arg))
            return (row, arg);
        return null;
    }

    //the usage line a bare /remember prints, no turn is dispatched
    internal const string RememberUsage =
        "usage: /remember <text>: bank a note to project memory, in the model's own words";

    //what /remember says in a seat without the tool its prompt names, no turn is dispatched
    internal const string RememberUnarmed = "/remember needs memory_write, which is not armed this session";

    //the last assistant message with text and the nearest user text before it, null when the model has not answered in text
    public static (string User, string Assistant)? LastTextExchange(Conversation convo)
    {
        var msgs = convo.Messages;
        var aIdx = -1;
        for (var i = msgs.Count - 1; i >= 0; i--)
            if (msgs[i].Role == "assistant" && msgs[i].Content is { Length: > 0 }) { aIdx = i; break; }
        if (aIdx < 0) return null;
        for (var i = aIdx - 1; i >= 0; i--)
            if (msgs[i].Role == "user" && msgs[i].By is null && msgs[i].Content is { Length: > 0 } u)   //a tool's image record is not the user's words, the search goes past it
                //a background end is not the user's words, so its head line names it and its output stays out of the summary
                return (msgs[i].Background is not null ? Gatto.Core.Tools.BackgroundTasks.HeadOf(u)
                    : msgs[i].Skill is { } skill ? Gatto.Core.Skills.SkillInvocation.Kept(skill)   //a skill keeps where it is and not its body
                    : u, msgs[aIdx].Content!);
        return null;
    }

    //the shared /compact body, and a null summary leaves the conversation and its session file untouched
    public static async Task<Conversation?> CompactAsync(
        Compactor compactor, Conversation convo, SessionStore? sessions,
        Func<ComposedSystem> recomposeSystem, ITurnObserver observer, CancellationToken ct,
        int? contextBudget = null, Action<string>? onSummary = null,
        Action<MemoryPiggyback.Extraction>? bankCandidates = null, string? doNotRepeat = null, ContextUsageState? usage = null,
        bool memorySection = true)
    {
        var oldPath = sessions?.CurrentPath;          //read before StartSuccessor, which clears the path
        var lastExchange = LastTextExchange(convo);
        var rawSummary = await compactor.SummarizeAsync(
            convo, observer, ct, windowTokens: contextBudget, doNotRepeat: doNotRepeat, usage: usage, memorySection: memorySection);
        if (rawSummary is null)
        {
            //the compactor's reason, which carries the kept replies' path when no earlier line of this compaction named it
            var why = ct.IsCancellationRequested ? null : compactor.LastFailure;
            var head = ct.IsCancellationRequested ? "compact stopped" : why is null ? "compact failed" : $"compact failed: {why.TrimEnd('.')}";
            var line = head + ", session unchanged" + (why is null ? compactor.KeepLocationOnce() : "");
            if (ct.IsCancellationRequested) observer.OnNotice(line);   //the user stopped it, so nothing failed
            else observer.OnFailure(line);
            return null;                              //null tells the caller to abort, the old session stays live
        }
        //project memory banks here because the user chose this boundary, and the stripped text is what the rest of the method sees
        var extraction = MemoryPiggyback.Extract(rawSummary);
        var summary = extraction.StrippedSummary;
        if (extraction.Candidates.Count > 0 || extraction.Dropped > 0)
            bankCandidates?.Invoke(extraction);
        //the session_summary hook fires here with no extra model call, before the rotation so the caller emits on the current conversation
        onSummary?.Invoke(summary);
        //the compact block stays final, a later block would be swallowed into the resume graft --continue builds
        var composed = recomposeSystem();             //a fresh read of the context files on disk, so the prompt matches what is there now
        var systemText = composed.Text + "\n\n" + Compactor.BuildContext(summary, oldPath ?? "(unsaved session)", lastExchange);
        sessions?.StartSuccessor();                   //later saves open a new file of the same session, so the old transcript is left alone
        var fresh = new Conversation(systemText, baseline: composed.Baseline);
        sessions?.Save(fresh);
        return fresh;
    }

    //runs CompactAsync and, on success, adopts the fresh conversation and lets the 85% offer fire again
    internal async Task<bool> HandleCompactAsync(ITurnObserver renderer, CancellationToken ct, CtxState? ctx = null)
    {
        _lastCompactBanked = (0, 0);   //reset per compact, so a later confirmation cannot repeat an earlier count
        _lastCompactBeforePercent = ctx?.Percent;   //the percent the footer showed, read before anything here mutates
        _lastCompactImagesDropped = convo.Messages.Sum(m => m.Images?.Count ?? 0);   //counted before the rebuild, when the images are still in history
        _lastCompactOutcome = null;    //reset per compact, like the counts above
        _lastBankFailure = null;       //reset per compact, so a failure from an earlier one cannot leak
        _lastSuppressionUnfed = 0;     //how many index lines were dropped for budget, set below and reset per compact

        //the bank follows the seat's memory_write, so a seat without it is neither asked for facts nor has any written
        var writesMemory = loop.Arms("memory_write");
        var bank = writesMemory ? piggyback : null;
        //the index is composed from disk because the cached system message misses facts written mid-session, and Compose is total so no try/catch is needed
        string? doNotRepeat = null;
        if (bank is not null)
        {
            var index = bank.ComposeIndex();
            doNotRepeat = Compactor.SuppressionAddendum(index);
            _lastSuppressionUnfed = index.TruncatedLines;
        }
        //build the Compactor here, /role can change modelName and a captured one would keep summarizing with the stale launch model
        string? capturedSummary = null;
        Conversation? fresh;
        SetReasoningPassthrough(renderer, true);   //the dimmed summary streams as reasoning, so the preview filter must pass it through
        try
        {
            fresh = await CompactAsync(new Compactor(client, modelName, loop.RequestShape, loop.Trace, keepRejectedIn: sessions), convo, sessions, recomposeSystem, renderer, ct,
                contextBudget: contextBudget, onSummary: s => capturedSummary = s,
                doNotRepeat: doNotRepeat, usage: _usageState, memorySection: writesMemory,
                bankCandidates: bank is null ? null : ex =>
                {
                    var banked = BankMemory(ex.Candidates, renderer).Banked;
                    _lastCompactBanked = (banked, ex.Dropped);
                    //recorded even when nothing banked, a zero with heading_found:true is the case that matters
                    _lastCompactOutcome = new MemoryBankOutcome(
                        ex.HeadingFound, ex.Candidates.Count, banked, ex.Dropped);
                });
        }
        finally { SetReasoningPassthrough(renderer, false); }
        if (fresh is null) return false;
        _lastCompactSummary = capturedSummary;   //the rich loop shows it as the new session's lead
        //the session_summary hook fires here with the summary just produced and no extra model call, before convo rotates
        if (capturedSummary is not null && hooks is not null)
            await hooks.EmitSessionSummaryAsync(new HookPayload(
                Summary: new SummaryInfo(capturedSummary, DateTimeOffset.Now, modelName, GistOfConversation())));
        convo = fresh;
        _offered = false;   //a fresh session may cross 85% again
        loop.ResetAutoCompact();   //the user's own compaction worked, so the automatic one may run again
        _usageState.Clear();   //the old reading describes a conversation that no longer exists
        ctx?.RecordUsedTokens(null);   //clears the context figure too, there is none on the plain path
        return true;
    }

    //the empty folders /init makes before its turn, each with the ignore file above it. a failure is swallowed so the other is still made and /init reaches the model
    private void EnsureInitFolder()
    {
        foreach (var name in new[] { "memory", "mailbox" })
        {
            try { Watch.CreateFolder(Path.Combine(Gatto.Core.Home.GattoFolder.DataFor(cwd), name)); }
            catch (Exception) { }
        }
    }

    internal const string WildUsage =
        "usage: /wild [always|never]: toggle wild mode; always/never also persists for this project";

    //shared /wild dispatch, the persistence variants return two lines. every string is a literal but the forbidding file's path, which goes through Sanitize, and Shift+Tab comes through here too
    private IReadOnlyList<SystemLine> HandleWild(string arg)
    {
        if (wild is null) return ["wild mode is unavailable in this session"];
        if (wild.ForbiddenBy is { } by && (arg == "always" || (arg == "" && !wild.On)))
            return [new($"wild mode stays off: {TermText.Sanitize(by)} sets \"wild\": false for this project", SystemTone.Warn)];
        switch (arg)
        {
            case "":
                wild.On = !wild.On;
                return [WildSays(wild.On)];
            case "always":
                wild.On = true;
                persistWild?.Invoke(true);
                return [WildSays(true), CommandText.WildSaved(true)];
            case "never":
                wild.On = false;
                persistWild?.Invoke(false);
                return [WildSays(false), CommandText.WildSaved(false, changeable: wild.ForbiddenBy is null)];   //under the project's veto /wild always is refused
            default:
                return [WildUsage];
        }
    }

    //wild on takes the guard away, so it draws as a warning and off does not
    private SystemLine WildSays(bool on) => new(CommandText.WildLine(on, _glyphs), on ? SystemTone.Warn : SystemTone.Plain);

    //the /wild answer through either sink, the Shift+Tab key and the slash command cannot drift
    private void SayWild(string arg, Action<SystemLine> say, RichState s)
    {
        foreach (var line in HandleWild(arg)) say(line);
        s.Refresh();          //the footer's wild chip must reflect the flip
    }

    //the mode is for the process: /sandbox says its state, on turns it on, and off names what keeps it on
    internal SystemLine HandleSandbox(string arg)
    {
        if (sandbox is null || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return "sandbox off";
        switch (arg)
        {
            case "":
                return TermText.Sanitize(sandbox.Line);
            case "on":
                try { sandbox.TurnOn("/sandbox on"); }
                catch (GattoConfigException ex) { return new(TermText.Sanitize(ex.Message), SystemTone.Fail); }
                return TermText.Sanitize(sandbox.Line);
            case "off":
                return sandbox.On ? new SystemLine(TermText.Sanitize(sandbox.OffRefusal), SystemTone.Warn) : TermText.Sanitize(sandbox.Line);
            default:
                return SandboxUsage;
        }
    }

    internal const string SandboxUsage = "usage: /sandbox [on]";

    //writes the last reply to the path the user typed, or to a name of its own on a bare save, and never replaces a file. the model cannot type a command, so only the gatto home is refused
    internal SystemLine HandleSave(string arg)
    {
        if (LastTextExchange(convo)?.Assistant is not { } text) return new("nothing to save", SystemTone.Warn);
        if (arg.Length == 0) arg = BareSaveName(cwd, DateTime.Now);
        try
        {
            var path = Gatto.Core.Tools.ToolArgs.Resolve(cwd, arg);
            if (WithSeparator(path).StartsWith(WithSeparator(Path.GetFullPath(Gatto.Core.Home.GattoHome.Resolve())), StringComparison.OrdinalIgnoreCase))
                return new(SaveIntoHome, SystemTone.Fail);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            FileStream file;
            //the open is the refusal, so a file that appears after any earlier look is still never replaced
            try { file = new FileStream(path, FileMode.CreateNew, FileAccess.Write); }
            catch (IOException) when (File.Exists(path)) { return new(TermText.Sanitize($"{arg} exists"), SystemTone.Fail); }
            using (file) file.Write(bytes);
            return TermText.Sanitize($"saved {Plural.Of(bytes.Length, "byte")} to {path}");
        }
        catch (Exception ex) { return new(TermText.Sanitize($"not saved: {ex.Message}"), SystemTone.Fail); }
    }

    //a folder path with one trailing separator, so a sibling whose name starts with the home's is not read as inside it
    private static string WithSeparator(string path) => path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    //the working folder's name and the local time to the second, so a bare save asks no model and costs no request
    internal static string BareSaveName(string cwd, DateTime now)
    {
        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd));
        var stamp = now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        return (folder.Length > 0 ? folder + "-" : "") + stamp + ".md";
    }

    internal const string SaveIntoHome = "/save does not write into the gatto home";

    //the exact inverse of a bare /wild that turned wild on, for this session only
    private string HandleSafe()
    {
        if (wild is null) return "wild mode is unavailable in this session";
        if (!wild.On) return "wild mode is off";
        wild.On = false;
        return CommandText.WildLine(false, _glyphs);
    }

    //the /safe answer through either sink
    private void SaySafe(Action<SystemLine> say, RichState s)
    {
        say(HandleSafe());
        s.Refresh();
    }

    internal const string ToolsUnavailable = "the tool list is unavailable in this session";

    internal const string NoToolsArmed = "no tools are armed this session";

    //the policy rows the rich panel and the plain render read, one method so the two cannot differ on what they were handed
    private IReadOnlyList<(string Extension, string Line)> PolicyRows() =>
        listPolicy?.Invoke() ?? Array.Empty<(string, string)>();

    //the plain path never paints, so a plain theme is the right one to measure with
    private string RenderToolsList()
    {
        if (listTools is null) return ToolsUnavailable;
        var width = 80;
        try { if (Console.WindowWidth > 20) width = Console.WindowWidth - 4; } catch { } //no console, so the 80 default stands
        return CommandText.RenderToolsListFor(listTools(), PolicyRows(), new Theme(TermCaps.Plain), width, _glyphs);
    }

    internal const string PermissionsUsage =
        "usage: /permissions [all | revoke <n>]: list or revoke standing grants";

    internal const string PermissionsUnavailable = "permissions are unavailable in this session";

    //shared /permissions dispatch, a bad revoke argument is a friendly error that changes nothing
    private string HandlePermissions(string arg)
    {
        if (permissions is null) return PermissionsUnavailable;
        if (arg.Length == 0) return CommandText.RenderPermissionsList(permissions, glyphs: _glyphs, wildOn: wild?.On);
        if (string.Equals(arg, "all", StringComparison.Ordinal))
            return CommandText.RenderPermissionsList(permissions, all: true, glyphs: _glyphs, wildOn: wild?.On);

        var parts = arg.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], "revoke", StringComparison.Ordinal))
            return PermissionsUsage;

        var numberText = parts[1].Trim();
        if (!int.TryParse(numberText, out var n))
            //int.TryParse fails the same way for overflow and for garbage, so a numeric value that does not fit is answered as an out-of-range index
            return LooksNumeric(numberText)
                ? $"no grant numbered {numberText}, /permissions lists the current grants"
                : $"'{numberText}' is not a number: {PermissionsUsage}";

        var removed = permissions.RevokeAt(n - 1);   //the listing numbers grants from 1, the store counts from 0
        if (removed is null)
            return $"no grant numbered {n}, /permissions lists the current grants";

        return PermissionsPanel.Revoked(removed);
    }

    //an optionally signed run of ASCII digits, which is a different question from whether the value fits in an int
    private static bool LooksNumeric(string s)
    {
        var i = s.Length > 0 && (s[0] == '+' || s[0] == '-') ? 1 : 0;
        if (i >= s.Length) return false;
        for (; i < s.Length; i++)
            if (!char.IsAsciiDigit(s[i])) return false;
        return true;
    }

    //the percent the next request takes of the window, the plain path's stand-in for the footer
    private int? EstimatedPercent() =>
        contextBudget is int b && b > 0
            ? (int)Math.Round(100.0 * RequestTokens(convo.MessagesSnapshot()) / b)
            : null;

    //the /compact confirmation line, silent about zero banked and always reporting a non-zero drop count
    internal string CompactedLine(CtxState? ctx = null)
    {
        //both figures come from the footer's own CtxState, sampled before and after, so the number told is the number shown
        var after = ctx?.Percent ?? EstimatedPercent();
        var line = (_lastCompactBeforePercent, after) switch
        {
            (int before, int a) => $"compacted {_glyphs.Dot} ctx {before}% {_glyphs.Right} {a}%",
            (_, int a) => $"compacted {_glyphs.Dot} ctx {a}%",
            _ => "compacted",
        };
        //a compacted history is text, so report how many images went with it
        if (_lastCompactImagesDropped > 0)
            line += $" {_glyphs.Dot} {_lastCompactImagesDropped} image{(_lastCompactImagesDropped == 1 ? "" : "s")} dropped";
        var (appended, dropped) = _lastCompactBanked;
        if (appended > 0) line += $" {_glyphs.Dot} {Plural.Of(appended, "memory candidate")} banked";
        if (dropped > 0)
            line += appended > 0
                ? $", {dropped} dropped over cap"
                : $" {_glyphs.Dot} {Plural.Of(dropped, "memory candidate")} dropped over cap";
        //a partial suppression is never silent, the line says how many facts were not fed
        if (_lastSuppressionUnfed > 0)
            line += $" {_glyphs.Dot} {Plural.Of(_lastSuppressionUnfed, "fact")} over budget not fed to the summarizer";
        return line;
    }

    //a failed bank warns and reports zero instead of taking down the compact boundary it hangs off
    private (int Banked, int Skipped) BankMemory(IReadOnlyList<string> candidates, ITurnObserver observer)
    {
        _lastBankFailure = null;   //cleared per attempt, so a rotation cannot repeat an earlier failure
        if (piggyback is null || candidates.Count == 0) return (0, 0);
        try { return piggyback.Bank(candidates); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            //recorded as well as warned, the observer channel alone loses this on a rotation
            _lastBankFailure = $"memory not updated: {ex.Message}";
            observer.OnFailure(_lastBankFailure);
            return (0, 0);
        }
    }

    internal const string RoleSwitchFailed = "role switch failed";
    internal const string EffortUnavailable = "effort switching is unavailable in this session";

    //the effort is written above the tools, so a change moves the prompt's first bytes and the server cannot reuse what it read. no timing number, the cost is the server's
    internal const string EffortRereadsLine = "the next request reads the whole conversation again";
    internal const string ModelSwitchFailed = "model switch failed";
    internal const string ModelSwitchUnavailable = "model switching is unavailable in this session";
    //the word a user types to add a model, one const so the dispatch and the help row agree
    internal const string AddModelArg = "add";

    //new answers exactly as add does, so the word is not read as a model id
    internal const string NewModelArg = "new";

    //the sentence that sends the user to another terminal and back, all three clauses are needed
    internal const string AddMovedText =
        "adding a model needs its own terminal, run gatto model there, then /model to switch to it";

    //the word that names a model's files, chosen so it cannot collide with a model id
    internal const string QuantArg = "quant";

    //the word that forgets a file, a const beside QuantArg so nothing spells it differently
    internal const string RemoveArg = "rm ";

    //bare /model shows the panel and returns the picked id and the level the user moved its row to, null when cancelled or left alone
    private (string? Id, string? Level, bool Answered) ShowModelPicker(ITurnObserver renderer)
    {
        if (listModels is null || picker is null) return (null, null, false);

        //d writes the default and the rows are rebuilt from what the write left, so the word cannot outlive a failed write
        int? openAt = null;
        while (true)
        {
            var items = listModels().ToList();
            if (items.Count == 0)
            {
                //send the user to gatto model, which is where a model is added now
                renderer.OnWarning("no models, run gatto model to add one");
                return (null, null, false);
            }

            //the d key is declared only when there is somewhere to write it, a picker cannot report a key it never got
            var shown = items;
            var keys = new List<FooterKey> { new("Enter", "switch") };
            if (setDefault is not null) keys.Add(new("d", "default"));
            keys.Add(new("Esc", "close"));
            var fields = new PanelFields("model", keys,
                Header: items.Any(i => i.Columns is { Count: > 0 }) ? ["ctx", "file"] : null,
                Role: roleName, Legend: modelMarkLegend,
                Under: items.Any(i => i.Levels is { Count: > 0 })
                    ? new PanelUnder.Setting("default effort", i => shown[i].Levels, i => shown[i].DefaultEffort)
                    : null);
            var outcome = picker.ShowPanel(new PanelSpec(items, fields, setDefault is null ? null : DefaultKey, openAt));

            if (outcome.Pick is PickOutcome.Control { Key: 'd', Cursor: var at })
            {
                //every row is a model, so the only guard is the cursor's range, and the level is written only after the model was
                if (at >= 0 && at < items.Count)
                {
                    var problem = setDefault!(items[at].Id);
                    if (problem is null && setDefaultEffort is not null && items[at].Levels is { Count: > 0 } && outcome.Setting is { } level)
                        problem = setDefaultEffort(items[at].Id, level);
                    if (problem is not null) renderer.OnFailure(problem);
                }
                openAt = at;
                continue;
            }

            if (outcome.Pick.PickedRow is not { } chosen)
            {
                //a plain terminal could not select from the list it printed, so tell the user how to switch
                if (!IsRichTerminal()) renderer.OnWarning("type /model <name> to switch");
                return (null, null, false);
            }

            //a level left where the row had it is no request, the switch lands the role's or the flag's level as it always did
            return (items[chosen].Id, outcome.Moved ? outcome.Setting : null, false);
        }
    }

    //the key that writes the default, allocated once rather than per repaint
    private static readonly char[] DefaultKey = ['d'];

    //s applies the row for this session only and writes no profile, Enter is the persisting pick
    private static readonly char[] EffortSessionOnlyKey = ['s'];

    //the /effort body both call sites share, a typed level always persists and the picker's s key is the only session-only way
    private string? HandleEffortCommand(string arg)
    {
        if (arg.Length == 0)
        {
            if (IsRichTerminal() && listEfforts is not null && picker is not null)
            {
                var items = listEfforts().ToList();
                if (items.Count > 0)
                {
                    var fields = new PanelFields("effort",
                        [new("Enter", "save"), new("s", "this session"), new("Esc", "close")],
                        Role: roleName, Legend: "current", Under: new PanelUnder.Sentence(i => items[i].Sentence),
                        SearchWhenLong: false);
                    var outcome = picker.ShowPanel(new PanelSpec(items, fields, EffortSessionOnlyKey));
                    var picked = CommandText.InterpretEffortPick(items, outcome.Pick);
                    return picked is { } p ? ApplyEffort(p.LevelArg, p.Persist) : null;
                }
            }
            return CommandText.EffortUsage(thinkingName, thinkingToggle, thinkingUnavailable);
        }
        return ApplyEffort(arg, persist: true);
    }

    //the one seam all three effort changes go through, so a typed level and a picked one cannot resolve differently
    private string ApplyEffort(string levelArg, bool persist)
    {
        if (setEffort is null) return EffortUnavailable;
        var before = thinkingName;
        var result = setEffort(levelArg, persist);
        if (result.Success) thinkingName = result.LevelName;
        if (result.Success && result.Thinking is { } thinking) convo.SetThinking(thinking);
        //only a level that moved, in a session that has talked, costs a full read, the first request reads everything anyway
        var rereads = result.Success && !string.Equals(before, result.LevelName, StringComparison.Ordinal)
            && convo.Messages.Any(m => m.Role != "system");
        return rereads ? result.Message + ", " + EffortRereadsLine : result.Message;
    }

    //a short label for the conversation, its first user turn read from the top of the transcript
    private string GistOfConversation()
    {
        for (var i = 0; i < convo.Count; i++)
            if (convo.Messages[i].Role == "user" && convo.Messages[i].Content is { } c)
                return CommandText.MakeGist(convo.Messages[i].Skill is { } skill ? Gatto.Core.Skills.SkillInvocation.Row(skill) : convo.Messages[i].Typed ?? c);   //the gist of a skill or a command is the typed line, not the text it sent
        return "";
    }


    //the two answers a bare /model quant gives, the refusal of an unmanaged endpoint else the file rows, said through the caller's sink
    private void SayModelQuant(Action<SystemLine> say)
    {
        if (unmanagedNotice is { Length: > 0 } unmanaged) say(new(unmanaged, SystemTone.Warn));
        else say(CommandText.QuantLines(modelFiles, _glyphs));
    }

    //the one body behind /model, it returns true only when a switch happened and hands the caller the line to say in its place
    private bool HandleModelCommand(string trimmed, ITurnObserver picker, Action<SystemLine> say,
        out string? switchNotice, out string? effortNotice)
    {
        switchNotice = null;
        effortNotice = null;
        //refuse before the picker, a connect endpoint does not swap models and a picker there could arm one against a server gatto does not manage
        if (unmanagedNotice is { Length: > 0 } unmanaged)
        {
            say(new(unmanaged, SystemTone.Warn));
            return false;
        }

        var arg = trimmed.Length > 6 ? trimmed[6..].Trim() : "";

        //set only when the wizard's done step answered, in the same branch as the id so the two cannot part
        var answered = false;
        string? movedLevel = null;

        //both verbs parse and answer with a line since the shelf moved to gatto model, and nothing about the session changed so they answer false
        if (arg == AddModelArg || arg == NewModelArg)
        {
            say(AddMovedText);
            return false;
        }


        //the bare /model quant lists the files the model holds, it is read-only and answers false so the caller must not refresh the chip
        if (arg == QuantArg)
        {
            SayModelQuant(say);
            return false;
        }

        //the quant switch answers false so the caller does not recompose, and quant rm is matched before it or rm reads as a file name
        if (arg.StartsWith(QuantArg + " " + RemoveArg, StringComparison.Ordinal))
        {
            var name = arg[(QuantArg.Length + RemoveArg.Length + 1)..].Trim();
            say(name.Length == 0 ? $"which file? /model {QuantArg} {RemoveArg} <name>"
                : removeQuant is null ? "removing a file isn't available in this session"
                : removeQuant(name));
            return false;
        }

        if (arg.StartsWith(QuantArg + " ", StringComparison.Ordinal))
        {
            var name = arg[(QuantArg.Length + 1)..].Trim();
            say(name.Length == 0 ? CommandText.QuantLines(modelFiles, _glyphs)
                : switchQuant is null ? "switching files isn't available in this session"
                : switchQuant(name));
            return false;
        }

        if (arg.Length == 0 && listModels is null && cloudSwitchHint is { } hint)
        {
            say(hint);
            return false;
        }

        if (arg.Length == 0)
        {
            var (chosen, level, chosenWasAnswered) = ShowModelPicker(picker);
            if (chosen is null) return false;   //cancelled, or a plain terminal which printed the list
            arg = chosen;
            movedLevel = level;
            answered = chosenWasAnswered;
        }
        if (switchModel is null)
        {
            say(new(ModelSwitchUnavailable, SystemTone.Fail));
            return false;
        }
        var result = switchModel(arg, answered);
        if (!result.Success)
        {
            say(new(result.Message ?? ModelSwitchFailed, SystemTone.Fail));
            return false;
        }

        switchNotice = result.Message;
        modelName = result.ModelId;
        contextBudget = result.ContextBudget;
        probedNCtx = result.ProbedNCtx;
        thinkingName = result.ThinkingName;   //null when the new model has no map, the chip hides
        thinkingToggle = result.ThinkingIsToggle;   //a /model switch can change the reasoning shape (binary or levels)
        thinkingUnavailable = result.ThinkingIsUnavailable;
        if (result.SystemText is not null) convo.ReplaceSystem(Compactor.KeepSummary(result.SystemText, convo.SystemText), result.Baseline);
        else if (result.Baseline is not null) convo.MoveBaseline(result.Baseline);   //same text, new baseline, so the record names the model now in use
        _usageState.Clear();   //the old reading describes a conversation and model pairing that is gone
        //after the switch, so the level lands on the new model, and through the one seam that keeps the chip and the thinking mark true
        if (movedLevel is not null) effortNotice = ApplyEffort(movedLevel, persist: false);
        return true;
    }
}
