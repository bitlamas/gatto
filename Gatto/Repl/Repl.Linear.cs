using System.Runtime.ExceptionServices;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Repl.Commands;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Repl.Render.Pointer;
using Gatto.Terminal;

namespace Gatto.Repl;

//the rich face's composer loop and the dispatch of each line it queues
public sealed partial class Repl
{
    //the composer's own task feeds a FIFO the dispatcher consumes, and every paint takes the gate while editor.Read waits outside it
    private async Task<int> RunLinearLoopAsync(RichState s, LineEditor editor, DispatchQueue queue,
        ArmedChord chords, Gatto.Terminal.IClipboard clip, CancellationToken appCt)
    {
        Ready();
        var idleView = new EditorView(new List<string> { "" }, 0, 0);
        var lastView = idleView;         //written and read only under the gate, see RedrawLocked
        //reads lastView by reference so it sees the current composer contents, and a selected background cell counts as content so Esc goes to the editor rather than the turn
        s.ComposerEmpty = () => lastView.Lines.Count == 1 && lastView.Lines[0].Length == 0 && lastView.CaretVisible;
        var stopped = false;             //teardown latch, written and read only under the gate
        var endedTasks = 0;              //the background tasks the teardown ended, which the exit block says
        var degraded = false;            //renderer degrade latch, written and read only under the gate
        //the pump died, console gone or a dispatch that never recovered, read once at the exit epilogue so the session can say why it ended
        var pumpDied = false;
        Exception? fault = null;         //the first fault wins, from the composer task, the ticker or the resize poller

        //route diagnostics to the current renderer's system line, stderr would corrupt the alt screen, and drop them once stopped is set
        using var warnScope = warn?.Route(m => { lock (s.Gate) { if (!stopped) s.Renderer.OnWarning(m); } });

        //ends the session when the pump dies or Ctrl+C is pressed at rest, otherwise the dispatcher parks on the queue forever
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        var loopCt = loopCts.Token;
        s.CancelLoop = () => { try { loopCts.Cancel(); } catch (ObjectDisposedException) { } };

        //caller holds the gate, which is the ordering for lastView, and every repaint is unconditional
        void RedrawLocked(EditorView v)
        {
            lastView = v;
            if (stopped) return;     //skip the repaint once teardown has run
            if (degraded)
            {
                //after a degrade Repaint() is a no-op, so echo the composer inline or the user types blind while Enter still sends
                EchoComposerInline(s.Surface, v, s.Glyphs);
                return;
            }
            s.Painter.State.Composer = v;
            s.Painter.Repaint();
        }

        //a degrade ends the alt screen but not the session, so give the shell's mouse mode back now, and the call is idempotent
        s.OnDegraded = () => { degraded = true; s.RestoreMouseMode?.Invoke(); };
        s.Renderer.OnDegraded = s.OnDegraded;
        //the Alt+V key pastes an image and names Ctrl+V when there is nothing to paste, Ctrl+V itself belongs to the terminal
        var clipboardImages = clipboardImageSource ?? (OperatingSystem.IsLinux() ? new Gatto.Repl.Input.LinuxClipboardImages() : new Win32ClipboardImageNative());
        _clipboardImages = clipboardImages;   //the footer's Alt+V hint reads this field too
        //this runs on the editor thread mid-turn, so never read convo here, dedupe and caps happen at submit
        editor.OnPasteImage = () =>
        {
            var r = ImagePaste.Paste(clipboardImages, Path.Combine(GattoHome.Resolve(), "blobs"));
            lock (s.Gate)
            {
                //nothing stashed and nothing painted once the session is stopped
                if (stopped) return;
                foreach (var (path, bytes) in r.Unsaved ?? new Dictionary<string, byte[]>()) _unsavedPaste[path] = bytes;
                foreach (var c in r.Candidates)
                {
                    var n = ++_pastedCount;
                    //the display name is the placeholder the user sees, one naming scheme for the picture
                    _pendingPaste[n] = c.DisplayName is null
                        ? c with { DisplayName = ImageAttach.Placeholder(n) }
                        : c;
                    //the placeholder in the text is the attachment, where it can be seen, moved and deleted
                    editor.InsertAtCursor(ImageAttach.Placeholder(n));
                }
                //feedback goes on the composer header, and nothing is said on success since the placeholders already show what is attached
                if (r.Candidates.Count == 0)
                {
                    _pasteHint = r.Notice;
                    _pasteHintUntil = DateTime.UtcNow.AddSeconds(PasteHintSeconds);
                    //the frame needs a wake-up when the hint expires, RefreshStatus only runs on events, a timer that repaints is enough
                    _armHintExpiry?.Invoke(PasteHintSeconds * 1000 + 100);
                }
                s.Refresh();
                s.Painter.Repaint();
            }
        };

        //a tool result arriving moves the context figure, so the footer repaints through the loop's existing shared repaint
        s.OnContextChanged = RepaintChrome;
        s.Renderer.OnContextChanged = s.OnContextChanged;

        void Redraw(EditorView v) { lock (s.Gate) RedrawLocked(v); }
        void RedrawLast() { lock (s.Gate) RedrawLocked(lastView); }

        //armed before the first dispatch, so the first refusal can hand the text back down the composer's channel
        _restoreComposer = BuildRestoreComposer(handedBack => s.Pump?.EnqueueComposerGesture(handedBack), () => stopped);

        //the repaint any thread can call, take the gate, rebuild the frame, repaint, and skip it once stopped
        void RepaintChrome() { lock (s.Gate) { if (!stopped) { s.Refresh(); s.Painter.Repaint(); } } }
        onUsageChanged?.Invoke(RepaintChrome);
        _repaintChrome = RepaintChrome;
        //one reusable timer re-armed on each press so a hint vanishes by itself after the window, disposed at teardown
        var hintTimer = new System.Threading.Timer(_ => RepaintChrome(), null, Timeout.Infinite, Timeout.Infinite);
        //the timer only wakes the frame, and each hint's own staleness check drops it when RefreshStatus runs
        _armHintExpiry = ms => hintTimer.Change(ms, Timeout.Infinite);
        //one shot that takes the showing note away and puts up the next, armed again by each banner that carries a note
        var asideTimer = new System.Threading.Timer(_ =>
        {
            lock (s.Gate)
            {
                if (stopped || !DropAside()) return;
                s.Painter.Repaint();
                if (_asideItem is not null) _armAsideExpiry?.Invoke();   //the next note gets its own five seconds
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
        _armAsideExpiry = () => asideTimer.Change(AsideMs, Timeout.Infinite);
        if (_asideItem is not null) _armAsideExpiry();
        void OnHintChanged()
        {
            RepaintChrome();
            //re-arm only when a press left a chord armed, and the extra margin makes the shot fire after expiry
            if (chords.Armed != Chord.None)
                hintTimer.Change(CtrlCDoubleTapMs + 50, Timeout.Infinite);
        }
        //exposed through s so the mouse-off Ctrl+C handler on another thread can show the same hint
        s.OnHintChanged = OnHintChanged;

        //the one pusher, called when the queue changes, so the chrome and the queue cannot part
        void PublishQueueLocked() => s.Painter.State.QueueTexts = queue.Texts();

        //what the loop delivers at a round boundary, the row redrawn without it before the renderer commits its block. runs on the loop's thread, so the paint takes the gate
        _takeQueued = () =>
        {
            Watch? watch;
            lock (s.Gate) watch = _watch;
            //the letters the watch's budget allows, and what was taken told back to it in queue order, so a typed message between two letters resets the count where it stood
            var taken = queue.TakeQueuedForTurn(watch?.Budget() ?? int.MaxValue);
            if (taken.Count == 0) return [];
            //an end is not the user's typing, so it leaves the letter count where it stood
            watch?.Taken(taken.Where(e => !e.IsTask).Select(e => e.Kind));
            lock (s.Gate)
            {
                _endsTaken.AddRange(taken.Where(e => e.IsTask));
                _lettersTaken.AddRange(taken.Where(e => e.Kind == EntryKind.Watch && !e.IsTask));
                if (!stopped) { PublishQueueLocked(); RedrawLocked(lastView); }
            }
            return [.. taken.Select(e => new QueuedInput(e.Text, e.WatchPath, e.End))];
        };

        //the ends a turn delivered are marked when it is kept and parked in order when it rolled back. a kept turn's letters move to the archive after the gate, and a rolled-back letter is parked by its dispatcher
        _settle = kept =>
        {
            List<QueueEntry> letters;
            Watch? watch;
            lock (s.Gate)
            {
                var ends = _endsTaken.ToList();
                _endsTaken.Clear();
                letters = [.. _lettersTaken];
                _lettersTaken.Clear();
                watch = _watch;
                if (kept) foreach (var e in ends) _tasks?.Delivered(e.End!.Number);
                else
                {
                    for (var i = ends.Count - 1; i >= 0; i--) queue.Park(ends[i] with { Drawn = true });
                    if (ends.Count > 0) s.Painter.State.QueueTexts = queue.Texts();
                }
            }
            if (kept) ArchiveLetters(letters, watch, s);
        };

        //the letter lands in the row the moment it is read, mid-turn included, and a letter of a watch that was moved, turned off or ended by /new is dropped
        _watchSink = (watch, text) =>
        {
            lock (s.Gate)
            {
                if (stopped || !ReferenceEquals(_watch, watch)) return false;
                queue.EnqueueWatch(text);
                PublishQueueLocked();
                RedrawLocked(lastView);
                return true;
            }
        };

        //the one arming site of the background tasks, so -p, the plain face and a run_agent child run the flag in the foreground
        var tasks = new Gatto.Core.Tools.BackgroundTasks();
        //the sink is set before the context is armed, since an end with no sink is dropped
        tasks.Ended = end =>
        {
            lock (s.Gate)
            {
                //an end composed after a /new or the teardown belongs to a conversation that is gone
                if (stopped || end.Generation != tasks.Generation) return;
                queue.EnqueueTask(end);
                PublishQueueLocked();
                RedrawLocked(lastView);
            }
        };
        //a start repaints so the status line's cell counts the new shell at once, the cell reads the registry at paint
        tasks.Started = _ =>
        {
            lock (s.Gate) { if (!stopped) RedrawLocked(lastView); }
        };
        _tasks = tasks;
        armTasks?.Invoke(tasks);

        //the home's inbox key opens the seat's inbox once the sink exists, below the launch rows and any restored transcript. the row is this launch's state, so a resume says its own
        if (inbox && ArmWatch(SeatInbox(), hold: true, s, queue) is var opened) s.Renderer.CommitSystem(opened.Text, opened.Tone, transient: true);

        //one fault slot shared with the composer and resize tasks, the first fault wins, and the cancel is punted off the timer thread
        void OnChromeFault(Exception ex)
        {
            Interlocked.CompareExchange(ref fault, ex, null);
            _ = Task.Run(() => { try { loopCts.Cancel(); } catch (Exception) { } }, CancellationToken.None);
        }
        s.Ticker.OnFault = OnChromeFault;

        //resize poller, nothing else notices a resize while the composer parks on the pump, so it repaints once the drag settles
        var resize = new ResizeWatch(s.Surface.Width, s.Surface.Height);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!loopCt.IsCancellationRequested)
                {
                    await Task.Delay(ResizePollMs, loopCt);
                    if (resize.Sample(s.Surface.Width, s.Surface.Height)) RedrawLast();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { OnChromeFault(ex); }
        }, CancellationToken.None);

        //the composer task
        _ = Task.Run(() =>
        {
            string? rejected = null;   //only this task writes and reads it
            try
            {
                while (!loopCt.IsCancellationRequested)
                {
                    string text;
                    try
                    {
                        text = editor.Read(Redraw, rejected,
                            //the whole queue comes back at once with its permits, and an empty answer lets the editor recall history
                            pullQueue: () =>
                            {
                                lock (s.Gate)
                                {
                                    var taken = queue.DrainAll();
                                    if (taken.Count > 0 && !stopped) PublishQueueLocked();
                                    return taken;
                                }
                            },
                            chords: chords,
                            onQuit: () => s.CancelLoop?.Invoke(),
                            onHintChanged: OnHintChanged,
                            //a Ctrl+C with Ctrl+A's selection live copies through the same clipboard instance as a drag, no gate needed
                            onCopyText: text => clip.TrySet(text),
                            //every composer-selection set-site clears any live transcript or chrome span, so one selection domain is live at most
                            onComposerSelectionSet: BuildComposerSelectionSetHook(s.Painter, s.Gate, () => stopped),
                            cells: () => { lock (s.Gate) return BackgroundFactsNow(null).Cells; },
                            openCell: cell => OpenBackgroundOrSay(s, watchScreen: cell == StatusCell.Watch));
                    }
                    catch (ComposerPaintException) { throw; }   //a paint bug, rethrown so it is not mistaken for pump death
                    catch (Exception)
                    {
                        //nothing can be typed again, so end the session rather than leave the dispatcher blocked on a queue nobody fills
                        pumpDied = true;
                        return;
                    }
                    rejected = null;
                    if (text.Trim().Length == 0) continue;
                    var typed = text;
                    text = SlashAliases.Resolve(text);
                    //the placeholders beside a command seed the next Read here, where no restore can race the reseed
                    string? carry = null;
                    if (CommandAmongPlaceholders(text, KnownCommands()) is { } split) (text, carry) = split;
                    if (NoTerminalRefusal(text) is { } unattended)
                    {
                        s.Renderer.CommitSystemBetweenBlocks(unattended, tone: SystemTone.Warn);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //a background kill acts at once, at rest and during a turn alike, and never waits in the queue
                    if (KillNow(text, s))
                    {
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //the watch is armed, moved or turned off at once, at rest and during a turn alike, and never waits in the queue
                    if (WatchNow(text, s, queue))
                    {
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //the name is set at once too, at rest and during a turn alike, and never waits in the queue
                    if (NameNow(text, s))
                    {
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //these few command forms answer at once while a turn runs too, and every other form waits in the queue as it always has
                    if (SayNow(text, s))
                    {
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //what runs opens on this task, at rest and during a turn alike, the same panel Down and Enter and a press on the cell open
                    if (text.Trim() == "/tasks")
                    {
                        OpenBackgroundOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //the tools panel opens on this task too, read-only, so a turn running beside it changes nothing it shows
                    if (text.Trim() == "/tools")
                    {
                        OpenToolsOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //the skills panel opens here as well, read-only like the tools panel
                    if (text.Trim() == "/skills")
                    {
                        var skillSeed = OpenSkillsOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = skillSeed ?? carry;
                        continue;
                    }
                    //the extensions panel opens here too, read-only while a turn runs, and a worded form waits in the queue
                    if (text.Trim() == "/extensions")
                    {
                        OpenExtensionsOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //help opens here too, and Enter on a command hands its text back to the composer to finish, never to run
                    if (text.Trim() == "/help")
                    {
                        var seed = OpenHelpOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = seed ?? carry;
                        continue;
                    }
                    //the grants open here as well, read-only while a turn runs, and revoke with a number still waits in the queue
                    if (SlashCommands.IsPermissionsList(text))
                    {
                        OpenPermissionsOrSay(s);
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        rejected = carry;
                        continue;
                    }
                    //the context grid and the allowance answer at once while a turn runs, drawn where the composer was, and never wait in the queue
                    if (BypassNow(text, s) is { } answer)
                    {
                        lock (s.Gate) { if (!stopped) RedrawLocked(idleView); }
                        //the answer is awaited off this thread, so the composer keeps reading keys while a server answers
                        _ = OpenInfoPanelAsync(answer, s, () => stopped);
                        rejected = carry;
                        continue;
                    }
                    //the pending pastes live under the gate, and the file scan runs outside it so the painter never waits on a disk
                    bool pasted;
                    lock (s.Gate) pasted = ImageAttach.ReferencedIn(text, _pendingPaste).Count > 0;
                    if (queue.TryEnqueue(text, QueueKind(text, KnownCommands(), pasted, cwd)))
                    {
                        //one repaint clears the composer and shows the new queued row
                        lock (s.Gate) { PublishQueueLocked(); RedrawLocked(idleView); }
                        rejected = carry;
                    }
                    else
                    {
                        rejected = typed;           //handed back to the next Read as typed, which reseeds the composer
                        //cap hit, beep and keep the text, guarded by stopped so no bell is written into an erased chrome
                        lock (s.Gate) { if (!stopped) s.Surface.Write("\a"); }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                //a clean shutdown is not a fault
            }
            catch (Exception ex)
            {
                //a fault out of this body is stashed and re-raised on the dispatcher instead of dying unobserved, and the first fault wins
                Interlocked.CompareExchange(ref fault, ex, null);
            }
            finally
            {
                //any exit of this task ends the session, the composer is the only producer and the dispatcher would park forever otherwise
                try { loopCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }, CancellationToken.None);

        //the dispatcher paints too, and no exit from this loop skips chrome teardown
        try
        {
            while (!loopCt.IsCancellationRequested)
            {
                QueueEntry? taken;
                try { taken = await queue.TakeAsync(loopCt); }
                catch (OperationCanceledException) { break; }
                //null means Esc dropped this message after its permit, so the counts agree again and the loop just repaints
                if (taken is not { } input) { lock (s.Gate) { PublishQueueLocked(); RedrawLocked(lastView); } continue; }

                lock (_ctsLock) _dispatching = true;
                bool quit;
                try { quit = await DispatchLinearAsync(input, s, queue, appCt); }
                finally { EndDispatch(s); }
                if (quit) break;
                lock (s.Gate) { PublishQueueLocked(); RedrawLocked(lastView); }   //fresh status and ctx after the turn
            }
        }
        finally
        {
            //cancel the loop before loopCts is disposed, a /quit exit breaks the while without cancelling and the resize poller's next Task.Delay would throw
            try { loopCts.Cancel(); } catch (ObjectDisposedException) { }
            hintTimer.Dispose();            //stop a pending composer-hint expiry shot
            asideTimer.Dispose();
            try
            {
                endedTasks = TeardownChrome(s.Gate, s.Painter, s.Ticker, _chrome, () => stopped = true, Volatile.Read(ref fault),
                    () => tasks.KillAll(Gatto.Core.Tools.BackgroundTasks.AtQuit));
            }
            finally
            {
                armTasks?.Invoke(null);
                _tasks = null;
                _takeQueued = null;
                _watchSink = null;
                lock (s.Gate) { _watch?.Dispose(); _watch = null; }
                tasks.Dispose();
            }
            s.RestoreMouseMode?.Invoke();   //restore the shell's mouse and QuickEdit mode (idempotent, the degrade path and the exit hooks call it too)
        }
        //the alt screen is gone with the transcript, so Ended tells the exit block whether to reprint it or offer a resume
        Ended = EndOf(degraded, dumpOnExit, sessions?.CountForCwd() > 0, pumpDied) with { EndedTasks = endedTasks };
        if (!degraded) ExitEpilogue(s.Surface, s.Painter.Model, s.Theme, dumpOnExit, pumpDied, s.Glyphs);
        return 0;
    }

    //how the session ended, for the exit block the launcher prints once this loop has returned. it stays null on the plain loop, which keeps its own exit as it was.
    public SessionEnd? Ended { get; private set; }

    //the resume line needs a session to resume and a transcript that was not reprinted (a reprinted one is already the record)
    internal static SessionEnd EndOf(bool degraded, bool dumpOnExit, bool hasSessions, bool inputDied) =>
        new(Farewell: !degraded && !inputDied, Resume: !degraded && !dumpOnExit && hasSessions);

    //the transcript's exit on the restored main screen, it reports an input death or reprints the whole transcript on request
    internal static void ExitEpilogue(ITermSurface surface, TranscriptModel model, Theme theme, bool dumpOnExit,
        bool inputDied = false, Gatto.Terminal.GlyphSet? glyphs = null)
    {
        var width = surface.Width > 0 ? surface.Width : 80;
        if (inputDied)
            surface.Write(theme.Paint("gatto hit an input error, and your session is saved.", Theme.Warn) + "\n");
        if (!dumpOnExit) return;

        var sb = new System.Text.StringBuilder();
        foreach (var row in model.Items.SelectMany(i => i.Render(width, theme, glyphs)))
            sb.Append(row).Append(Ansi.Reset).Append('\n');
        if (sb.Length > 0) surface.Write(sb.ToString());
    }

    //this bracket starts and stops the purr, the body cannot end it early. the renderer is a Func, a /role swap mid-turn must still close the current turn
    internal static async Task<bool> DispatchBracketAsync(
        object gate, ChromePainter painter, ChromeTicker ticker, Func<StreamRenderer> renderer,
        IReadOnlyList<QueueEntryView> queued, IReadOnlyList<string> userLines, string kaomoji,
        IReadOnlyList<SlashCommands.Cmd> known, Func<Task<bool>> body,
        long promptEstimate = 0, Func<Render.Chrome.PurrFrames>? purrSet = null, string? classifyAs = null)
    {
        lock (gate)
        {
            painter.State.QueueTexts = queued;     //the dispatched message has left the queue
            renderer().CommitUser(userLines);      //the ❯ echo becomes scrollback
            renderer().BeginTurn();
            //only a submission that reaches the model purrs. classify the typed text, a typed //help reaches the model while the echo reads /help
            if (SlashCommands.ReachesModel(classifyAs ?? string.Join("\n", userLines), known))
                //the purr is drawn once per turn, the accordion must not change word mid-breath. the chooser is injected, a session without one draws the same frames
                ticker.StartTurn(kaomoji, promptEstimate,
                    purrSet is null ? Render.Chrome.PurrFrames.Full : purrSet());
        }
        try { return await body(); }
        finally
        {
            //call EndTurn before StopTurn, a Ctrl+C mid-tool leaves the tool row and its permission answer in the state and StopTurn would erase them
            renderer().EndTurn();
            //read the completion row before StopTurn stops the clock, and repaint there only when there is none so the composer stays put
            var purred = ticker.CompletionRow();
            ticker.StopTurn(repaint: purred is null);
            if (purred is not null) renderer().CommitCompletion(purred);
        }
    }


    //retire the ticker under the gate before the painter erases anything, a tick after that would paint onto a cleaned screen. returns how many background tasks it ended
    internal static int TeardownChrome(
        object gate, ChromePainter painter, ChromeTicker ticker, ChromeHandle? chrome,
        Action markStopped, Exception? fault, Func<int>? endTasks = null)
    {
        var ended = 0;
        try
        {
            lock (gate)
            {
                markStopped();
                ended = endTasks?.Invoke() ?? 0;   //the running tasks end with the session
                ticker.StopTurn();          //idempotent, and its own paint faults go to OnFault
                ticker.OnFault = null;
                if (chrome is not null) { chrome.Painter = null; chrome.Renderer = null; chrome.HoldModalSlot = null; }
                painter.Teardown();          //idempotent, it erases the chrome and never paints again
            }
        }
        catch when (fault is not null) { } //the console is sick, the fault below is the real story
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
        return ended;
    }

    //rewrites the current composer line at the cursor row when the painter is dead, a one-line fallback rather than a frame
    internal static void EchoComposerInline(ITermSurface surface, EditorView v, Gatto.Terminal.GlyphSet? glyphs)
    {
        var line = v.Lines.Count > 0 ? v.Lines[Math.Clamp(v.CursorLine, 0, v.Lines.Count - 1)] : "";
        surface.Write("\r" + Ansi.ClearLine + (glyphs ?? Gatto.Terminal.GlyphSet.Unicode).Prompt + " "
            + TermText.Sanitize(line));
    }

    //the rich session's mutable wiring, the reference types a /role swap or a status rebuild replaces live here so no caller holds a stale local
    private sealed class RichState
    {
        //the interface, so the session state does not name the concrete surface
        public ITermSurface Surface = null!;
        public Theme Theme = null!;

        //the one glyph set for the session, a rebuild hands the new painter the same set rather than resolving one again
        public Gatto.Terminal.GlyphSet Glyphs = Gatto.Terminal.GlyphSet.Unicode;
        public StreamRenderer Renderer = null!;
        public InputFrame Frame = null!;
        public Action Refresh = null!;
        public Action<Usage> OnUsage = null!;
        public CancellationTokenSource? TurnCts;

        //the one CtxState for the session, fed by RefreshStatus every turn so the compact offer reads the same instance instead of rebuilding one
        public CtxState? Ctx;

        //the one lock every painter serializes on, set once and handed to the /role replacement renderer so a swap keeps the same object
        public object Gate = null!;

        //the session's one painter and one turn ticker, both outlive a /role swap since the replacement renderer is built around them
        public ChromePainter Painter = null!;
        public ChromeTicker Ticker = null!;

        //cancels the linear loop on Ctrl+C at rest, set by RunLinearLoopAsync which owns the loop's token source
        public Action? CancelLoop;

        //the loop's degrade latch, a /role swap must re-point it at the replacement renderer or a degrade after the swap never reaches the loop
        public Action? OnDegraded;

        //the mid-turn footer refresh, a /role swap must re-point it at the replacement renderer or the footer stops moving after the change
        public Action? OnContextChanged;

        //restores the shell's mouse and QuickEdit mode, held here since the inputMode local is out of scope at the degrade latch and teardown
        public Action? RestoreMouseMode;

        //the composer hint repaint, held here so the Ctrl+C handler outside the loop can run the same repaint and expiry
        public Action? OnHintChanged;

        //the live composer-empty predicate, a closure over the published view so every read sees the current contents (null means empty until the loop starts)
        public Func<bool>? ComposerEmpty;

        //the panel slot's one owner at a time: the background panel tries it, a turn-thread prompt waits for it and holds it through its whole flow
        public readonly SemaphoreSlim ModalSlot = new(1, 1);

        //the open background panel's close, replaced per open and null while none is open, read and swapped under the gate
        public CancellationTokenSource? BackgroundClose;

        //the pump the background panel pushes its focus on
        public InputPump? Pump;
    }

    //a line of image placeholders and one command, in any order, is that command, and the placeholders go back to the composer as typed. null for any other line, a // escape included
    internal static (string Command, string Carry)? CommandAmongPlaceholders(string text, IReadOnlyList<SlashCommands.Cmd> known)
    {
        var (held, rest) = ImageAttach.SplitPlaceholders(text);
        if (held.Count == 0 || rest.Trim().Length == 0) return null;
        var gate = SlashGate.GateSlash(rest, known);
        if (gate.Literal || !(gate.Refused || SlashGate.IsSlashCommand(rest, known))) return null;
        return (rest.Trim(), string.Concat(held.Select(p => p + " ")));
    }

    //takes the attach decision above the turn bracket, a refusal from inside the body comes after the echo and the purr
    private async Task<bool> DispatchLinearAsync(QueueEntry entry, RichState s, DispatchQueue queue, CancellationToken appCt)
    {
        //a background task's end takes its own arm before the gate, since the user did not type it
        if (entry.End is { } end) return await DispatchBackgroundAsync(entry, end, s, queue, appCt);
        //a letter takes its own arm too, the user did not type it either
        if (entry.Kind == EntryKind.Watch) return await DispatchWatchAsync(entry, s, queue, appCt);
        Typed();   //a line the user typed, so the update note was seen by someone
        _helpHintLive = false;
        var input = entry.Text;
        //refuses an unknown command above the bracket, and clears the composer instead of handing the text back since a restore races the composer's own paint
        var submitted = input;   //what was typed, the bracket classifies this rather than the stripped text
        var gate = SlashGate.GateSlash(input, KnownCommands());
        if (gate.Refused)
        {
            s.Renderer.CommitSystem(gate.Refusal!, SystemTone.Warn);
            return false;
        }
        input = gate.Text;   //a typed // has lost its first slash, everything below sees the stripped text
        if (!gate.Literal && input.Trim() == "/new") EndTasksForNew(s, queue);

        var attach = AttachDecision.None;
        //the one place attachments are acquired, and the literal flag keeps a //help message on this arm since the stripped text reads as a command
        if (gate.Literal || !SlashGate.IsSlashCommand(input, KnownCommands()))
        {
            attach = PrepareAttachments(input, s);
            if (attach.Refused)
            {
                //commit only the cause's own sentence, the user still has to resend this message
                foreach (var line in attach.RefusalLines!) s.Renderer.CommitSystem(line, SystemTone.Warn);
                _restoreComposer?.Invoke(submitted);
                return false;
            }
            //clear the pending pastes only on the path that sends, so a command typed after an image keeps the image attached
            lock (s.Gate)
            {
                _pendingPaste.Clear();
                _unsavedPaste.Clear();   //a paste whose placeholder was deleted goes with its bytes, never written
            }
        }
        return await DispatchBracketAsync(s.Gate, s.Painter, s.Ticker, () => s.Renderer,
            queue.Texts(), input.Split('\n'), Cats.Face(_glyphs), KnownCommands(),
            () => DispatchLinearBodyAsync(input, s, queue, attach, appCt, gate.Literal),
            //what the model is about to re-read, measured before the turn appends anything
            promptEstimate: ScaledPromptEstimate(ContextBudget.Estimate(convo.Messages), _usageState.Ratio),
            purrSet: purrSet, classifyAs: submitted);
    }

    //the session's background tasks, armed by the rich loop alone and null outside it
    private Gatto.Core.Tools.BackgroundTasks? _tasks;

    //the ends the running turn's boundaries delivered, under the gate, and the settle the rich loop arms for them after the turn
    private readonly List<QueueEntry> _endsTaken = new();
    private Action<bool>? _settle;

    //the letters the running turn delivered, at rest or at a boundary, under the gate, which the settle archives when the turn is kept
    private readonly List<QueueEntry> _lettersTaken = new();

    //each letter of a kept turn moved to its archive outside the gate. a moved letter frees its name in the watch, and each failure is one row
    private void ArchiveLetters(IReadOnlyList<QueueEntry> letters, Watch? watch, RichState s)
    {
        if (letters.Count == 0) return;
        var session = sessions?.Identity.IdText;
        var readBy = session is null ? null
            : $"{Gatto.Core.Home.SeatName.Of(modelName, roleName)}/{session[..8]}";
        foreach (var e in letters)
        {
            if (e.WatchPath is not { } path) continue;
            var (moved, row) = Archive.Move(path, readBy, session, DateTimeOffset.Now);
            if (moved) watch?.Archived(path);
            if (row is not null) s.Renderer.CommitSystemBetweenBlocks(row, tone: SystemTone.Fail);
        }
    }

    //how many tasks the coming /new ended, said in the new transcript after its rotation
    private int _endedAtNew;

    //under the gate the generation advances first, so no end composed from here on is enqueued, then the queued and parked ends go with the conversation. the watch goes too, a new conversation is a new seat
    private void EndTasksForNew(RichState s, DispatchQueue queue)
    {
        lock (s.Gate)
        {
            _endedAtNew = _tasks?.KillAll(Gatto.Core.Tools.BackgroundTasks.AtNew) ?? 0;
            queue.DropTasks();
            s.Painter.State.QueueTexts = queue.Texts();
        }
        Disarm(s, queue);
    }

    //a letter at rest, on its own arm like an end: no gate, no attachments, the pending paste left pending, counted once however often a rollback parks it
    private async Task<bool> DispatchWatchAsync(QueueEntry entry, RichState s, DispatchQueue queue, CancellationToken appCt)
    {
        var head = entry.Text.Split('\n')[0].TrimEnd('\r');
        return await DispatchBracketAsync(s.Gate, s.Painter, s.Ticker, () => s.Renderer,
            queue.Texts(), [], Cats.Face(_glyphs), KnownCommands(),
            async () =>
            {
                var record = convo.UserRecord(entry.Text, watch: entry.WatchPath);
                if (!entry.Drawn) s.Renderer.CommitLetter(record);   //a parked letter's block stayed on screen from its first take
                Watch? watch;
                lock (s.Gate) { watch = _watch; _lettersTaken.Add(entry); }   //before the turn, since the settle that archives it runs inside RunModelTurnAsync
                if (!entry.Counted) watch?.Taken([EntryKind.Watch]);   //after its block, so a pause row follows the letter that reached K
                var kept = await RunModelTurnAsync(s, [],
                    ct => RunTurnGuardedAsync(loop, convo, record, s.Renderer, sessions, ct, s.Painter.Model, serverGone, _takeQueued), appCt);
                //a turn that rolled back before its first reply leaves the letter owed, so it waits at the head of the queue for the next entry
                if (!kept) lock (s.Gate) { queue.Park(entry with { Drawn = true, Counted = true }); s.Painter.State.QueueTexts = queue.Texts(); }
                return false;
            },
            promptEstimate: ScaledPromptEstimate(ContextBudget.Estimate(convo.Messages), _usageState.Ratio),
            purrSet: purrSet, classifyAs: head);
    }

    //a background task's end, on its own arm: no gate, no attachments and no typed echo, so a pending paste stays pending
    private async Task<bool> DispatchBackgroundAsync(QueueEntry entry, Gatto.Core.Tools.BackgroundEnd end, RichState s,
        DispatchQueue queue, CancellationToken appCt)
    {
        var head = Gatto.Core.Tools.BackgroundTasks.HeadOf(end.Text);
        var record = convo.BackgroundRecord(end.Number, end.Text, end.Gloss, end.IsError);
        return await DispatchBracketAsync(s.Gate, s.Painter, s.Ticker, () => s.Renderer,
            queue.Texts(), [], Cats.Face(_glyphs), KnownCommands(),
            async () =>
            {
                if (!entry.Drawn) s.Renderer.CommitBackground(record);   //a parked end's block stayed on screen from its first take
                var kept = await RunModelTurnAsync(s, [],
                    ct => RunTurnGuardedAsync(loop, convo, record, s.Renderer, sessions, ct, s.Painter.Model, serverGone, _takeQueued), appCt);
                //a turn that rolled back before its first reply leaves the end owed, so it waits at the head of the queue for the next message
                if (kept) _tasks?.Delivered(end.Number);
                else lock (s.Gate) { queue.Park(entry with { Drawn = true }); s.Painter.State.QueueTexts = queue.Texts(); }
                return false;
            },
            promptEstimate: ScaledPromptEstimate(ContextBudget.Estimate(convo.Messages), _usageState.Ratio),
            purrSet: purrSet, classifyAs: head);
    }

    //what a message attaches and why it may not send, the notices commit inside the turn and a refusal line stops the message
    private readonly record struct AttachDecision(
        IReadOnlyList<ImageRef>? Images,
        IReadOnlyList<ImageAttach.Notice> Notices,
        IReadOnlyList<string>? RefusalLines)
    {
        //nothing to attach and nothing to say, a slash command or a message with no images
        internal static AttachDecision None { get; } = new(null, Array.Empty<ImageAttach.Notice>(), null);

        internal static AttachDecision Send(IReadOnlyList<ImageRef>? images, IReadOnlyList<ImageAttach.Notice> notices) =>
            new(images, notices, null);

        internal static AttachDecision Refuse(params string[] lines) =>
            new(null, Array.Empty<ImageAttach.Notice>(), lines);

        internal bool Refused => RefusalLines is not null;
    }

    //what a typed text is in the queue: a command or a message that attaches waits for the dispatcher, so a mid-turn delivery is text only. any notice counts, an ambiguous name is a refusal there
    internal static EntryKind QueueKind(string text, IReadOnlyList<SlashCommands.Cmd> known, bool pasted, string cwd)
    {
        var trimmed = text.Trim();
        if (known.Any(c => SlashGate.TryMatchCommand(trimmed, c.Name, out _))) return EntryKind.Command;
        if (pasted) return EntryKind.Attachment;
        var scan = ImageAttach.Candidates(text, cwd);
        return scan.Found.Count > 0 || scan.Notices.Count > 0 ? EntryKind.Attachment : EntryKind.Plain;
    }

    //decides what this message attaches and commits nothing, so the caller owns the user-visible consequences and the pastes survive a refusal
    private AttachDecision PrepareAttachments(string input, RichState s)
    {
        //only images whose placeholder is still in the text attach, the placeholders stay in the message so the model knows where each picture sits
        IReadOnlyList<ImageRef> pasted;
        lock (s.Gate)
        {
            pasted = ImageAttach.ReferencedIn(input, _pendingPaste);
            _pasteHint = null;
            _pasteHintUntil = null;
        }
        //the attached set comes from the live conversation, an accumulated one duplicates after a restore. the notices merge in one place, ImageAttach
        var guarded = ImageAttach.Detect(input, cwd, pasted, ImageAttach.ShasIn(convo.Messages),
            AttachLimits.Default);
        var notices = guarded.Notices;

        //block the notices by kind rather than by their wording, and report all of them since a message can name two ambiguous files
        var blocked = notices.Where(n => n.Kind == ImageAttach.NoticeKind.Blocked)
                             .Select(n => n.Text).ToArray();
        if (blocked.Length > 0) return AttachDecision.Refuse(blocked);

        var collected = guarded.Attached;
        //refuse the attach when the model cannot see, a server without the projector answers HTTP 500 and the whole turn would die
        if (collected.Count > 0 && VisionUnavailable() is string why) return AttachDecision.Refuse(why);

        //the count question is checked last and a session with nobody to ask sends the batch, it is a courtesy rather than a wall
        if (guarded.NeedsConfirmation && !(_attachManyGranted?.Invoke() ?? false) && _confirmAttach is { } ask)
        {
            var answer = ask(collected.Count, collected.Count * ImageAttach.EstimatedTokensPerImage);
            //a No answer commits nothing, the count question was the sentence and a row about it would only repeat it
            if (answer == ConfirmAttachAnswer.No) return AttachDecision.Refuse();
            if (answer == ConfirmAttachAnswer.YesAlways) _grantAttachMany?.Invoke();
        }

        //a pasted image reaches the home only now that it is sent, and a write that fails keeps the message unsent with the reason
        try
        {
            lock (s.Gate) ImagePaste.SaveSent(collected, _unsavedPaste);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AttachDecision.Refuse($"could not save the pasted image: {ex.Message}");
        }

        //null when there are no images, an empty list would be a second way of saying nothing
        return AttachDecision.Send(collected.Count > 0 ? collected : null, notices);
    }

    //the reason an image cannot go to the answering model, or null when it can. only a definite false blocks an attach, unknown means no probe answered
    private string? VisionUnavailable() =>
        //a definite false only, a probe that could not answer leaves the bit null and an unknown must not block an attach
        probeServing?.Invoke() is { Vision: false }
            //on a session gatto does not serve the tail says nothing about switching models, /model refuses there
            ? unmanagedVisionNotice
              //when the encoder is already beside the model the tail names the one-key fix, otherwise the generic ending stands
              ?? "this model can't see images, message not sent. "
                 + (visionFixHint ?? "Remove the image tokens to send it anyway, or /model to one that can.")
            : null;

    //the command chain and the model turn, true ends the session. every status line is a system row, the bracket owns the echo, turn and purr
    private async Task<bool> DispatchLinearBodyAsync(string input, RichState s, DispatchQueue queue, AttachDecision attach,
        CancellationToken appCt, bool literal = false)
    {
        var trimmed = literal ? "" : input.Trim();

        if (trimmed == "/quit") return true;
        if (trimmed == "/new")
        {
            //hold the warning sink first, the recompose below and any extension hook can both raise a diagnostic
            using var held = warn?.Hold();
            //a system row committed here would be erased by the rotation below, which resets the display model
            var carry = new List<string>();
            _lastBankFailure = null;   //only this rotation's failure may be carried, BankMemory may not run at all
            //the recompose, the bookkeeping and the display reset are one seam, a separate reset would discard the system rows the recompose just committed
            var (next, compose) = NextSession();
            var banner = BannerItem(s.Theme, DisplayRole(), roleAvatar, modelName, versionLine, s.Glyphs, roleName);
            RotateForNew(compose, held,
                adopt: fresh =>
                {
                    fresh.SetGattoRole(roleName);          //every record after a reset carries the running role, as the launch's do
                    convo = fresh;
                    if (next is not null) sessions?.StartNew(next);
                    sessionName = null;                    //the name belongs to the session /new ends
                    s.Painter.AltScreen.Name(null);        //and the tab goes back to what the unnamed sequence holds
                    _offered = false;                      //a fresh session, so the 85% offer may fire again
                    _usageState.Clear();                   //the old reading describes a conversation that is gone
                    loop.ResetStripWarning();              //a fresh session reports its own first leak
                    loop.ResetAutoCompact();               //a fresh session may auto-compact again
                    newSession?.Invoke();                  //and a gate keeps nothing of the session that ended
                    _skillPathsSaid.Clear();               //a skill outside the home is named again
                    s.Ctx?.RecordUsedTokens(null);         //the same for the context figure
                    s.Refresh();                           //a fresh conversation, so the ctx estimate resets too
                },
                s.Painter.Model, s.Renderer, banner,
                null, carry);
            lock (s.Gate)
            {
                _asidesNext.Clear();   //the launch's notes went with the old transcript, and a new session says nothing of updates
                _asideItem = banner.Aside is null ? null : banner;
                if (_asideItem is not null) _armAsideExpiry?.Invoke();
            }
            //said after the rotation, which would erase it, and never saved, since the tasks were this process's
            if (_endedAtNew > 0) s.Renderer.CommitSystem($"ended {Gatto.Core.Plural.Of(_endedAtNew, "background task")}", transient: true);
            _endedAtNew = 0;
            if (SeedFirstMessage(convo, firstMessage))
            {
                ReplayTranscript(convo.Messages, s.Renderer, u => s.Renderer.CommitUser(u.Split('\n')), s.Renderer.CommitBackground, s.Renderer.CommitLetter, s.Renderer.CommitImages);
                s.Renderer.EndTurn();
            }
            //a new conversation is the same seat, so the key opens its inbox again with a fresh hold, below the role's opening as at launch
            if (inbox && ArmWatch(SeatInbox(), hold: true, s, queue) is var opened) s.Renderer.CommitSystem(opened.Text, opened.Tone, transient: true);
            s.Painter.Repaint();
            return false;
        }
        if (SlashGate.TryMatchCommand(trimmed, "/wild", out var wildArg))
        {
            SayWild(wildArg, s.Renderer.CommitAnswer, s);
            return false;
        }
        if (SlashGate.TryMatchCommand(trimmed, "/sandbox", out var sandboxArg))
        {
            s.Renderer.CommitAnswer(HandleSandbox(sandboxArg));
            return false;
        }
        if (SlashGate.TryMatchCommand(trimmed, "/save", out var saveArg))
        {
            s.Renderer.CommitAnswer(HandleSave(saveArg));
            return false;
        }
        if (trimmed == "/safe")
        {
            SaySafe(s.Renderer.CommitAnswer, s);
            return false;
        }
        if (SlashGate.TryMatchCommand(trimmed, "/permissions", out var permArg))
        {
            //revoke with a number and the usage line, since the list forms open the panel before the queue. one row per line
            foreach (var line in HandlePermissions(permArg).Split('\n'))
                s.Renderer.CommitAnswer(line);
            return false;
        }
        if (MatchRegistered(trimmed) is { } reg)
        {
            //one row per line, as /wild commits its lines
            await AnswerRegisteredAsync(reg.Row, reg.Arg, s.Renderer.CommitAnswer, s, appCt);
            return false;
        }
        if (trimmed == "/login")
        {
            //held like /compact, so Esc ends a handshake the way it ends a turn
            lock (_ctsLock) { s.TurnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
            try { s.Renderer.CommitAnswer(await LoginLineAsync(s.TurnCts!.Token)); }
            finally { lock (_ctsLock) { s.TurnCts?.Dispose(); s.TurnCts = null; } }
            s.Refresh();
            return false;
        }
        if (trimmed == "/logout")
        {
            s.Renderer.CommitAnswer(LogoutLine());
            return false;
        }
        if (trimmed == "/usage")
        {
            //held like /compact, so Esc ends a read the provider is slow to answer
            lock (_ctsLock) { s.TurnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
            try
            {
                var (sentence, figures) = await UsageAnswerAsync(true, row => s.Renderer.CommitAnswer(row, SystemTone.Dim, transient: true), s.TurnCts!.Token);
                if (figures is not null) s.Renderer.CommitUsage(figures);
                else s.Renderer.CommitAnswer(sentence!);
            }
            finally { lock (_ctsLock) { s.TurnCts?.Dispose(); s.TurnCts = null; } }
            s.Refresh();   //the re-read may move the footer's allowance
            return false;
        }
        if (trimmed == "/context")
        {
            var figures = await ContextFiguresAsync(appCt);
            if (figures is null) { s.Renderer.CommitAnswer(ContextUnavailable, SystemTone.Warn); return false; }
            //the transcript hangs gatto's rows under its gutter, which stands in for the screen's own two-cell margin
            s.Renderer.CommitContext(figures);
            return false;
        }
        if (trimmed == "/compact")
        {
            lock (_ctsLock) { s.TurnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
            var ok = false;
            //the same hold /new takes, opened around the whole handler since the recompose sits deep inside CompactAsync
            using var held = warn?.Hold();
            try { ok = await HandleCompactAsync(s.Renderer, s.TurnCts!.Token, s.Ctx); }
            finally { lock (_ctsLock) { s.TurnCts?.Dispose(); s.TurnCts = null; } }
            s.Refresh();                                   //tokens moved either way, summarizing is a real turn
            if (ok)
            {
                //reset the display model so it matches the fresh conversation, otherwise the pre-compact transcript stays on screen and the screen and the file diverge
                RotateDisplay(s.Painter.Model, s.Renderer,
                    _lastCompactSummary is { Length: > 0 } summary
                        ? new SessionLeadItem(summary, After: null) { Memory = _lastCompactOutcome }
                        : null,
                    CompactedLine(s.Ctx), held,
                    _lastBankFailure is { } bankFailure ? new[] { bankFailure } : Array.Empty<string>());
                SaveSession(sessions, s.Painter.Model, convo);
                s.Painter.Repaint();
            }
            return false;
        }
        if (trimmed == "/role" || trimmed.StartsWith("/role ", StringComparison.Ordinal))
        {
            var arg = trimmed.Length > 5 ? trimmed[5..].Trim() : "";
            var result = ApplyRoleSwitch(convo, switchRole, arg, roleName);
            //a bare /role says the running role and touches nothing, since its result carries no model to rebuild with
            if (result.Success && result.ModelName is null)
            {
                s.Renderer.CommitAnswer(CommandText.RoleLine(roleName));
            }
            else if (result.Success)
            {
                roleName = result.RoleName;
                modelName = result.ModelName!;
                thinkingName = result.ThinkingName;   //null when the new role has no map, the chip hides
                roleAvatar = result.RoleAvatar;
                firstMessage = result.FirstMessage;
                //a role without a tint takes the accent, so a switch away from a tinted role drops its colour
                var tint = result.RoleTint ?? (Theme.Accent, null);
                s.Theme.SetRoleTint(roleName, tint.Dark, tint.Light);
                //future assistant blocks take the new role's tint, committed ones read the accent
                s.Painter.Model.Role = roleName;
                //the tab follows the role too, until the folder title is in
                s.Painter.AltScreen.Retitle(TerminalTitle.For(DisplayRole()));
                //rebuild the objects that captured roleName and modelName at construction, and reuse the painter and ticker so the purr never blinks across the swap
                s.Refresh();                              //this also retargets painter.Frame and RoleForTint
                //build the renderer through the launch builder, and let the tail closure read the convo field since /new and /compact reassign it
                var next = BuildSessionRenderer(s.Painter, s.Surface, s.Theme, roleName, s.Ticker, s.Gate,
                    s.OnUsage, reasoning, () => convo.Messages.Count > 0 ? convo.Messages[^1] : null,
                    s.Glyphs, loop.Trace);
                next.AdoptTranscriptState(s.Renderer);     //hand the new renderer what the scrollback last ended with
                next.OnDegraded = s.OnDegraded;            //the loop's degrade latch too (both or neither)
                next.OnContextChanged = s.OnContextChanged;   //the mid-turn footer refresh too (both or neither)
                s.Renderer = next;
                //re-point the chrome handle at the new renderer, a stale one would leave the prompters orphaned
                if (_chrome is not null) { _chrome.Painter = s.Painter; _chrome.Renderer = s.Renderer; }
                s.Renderer.CommitAnswer(CommandText.RoleLine(roleName));
                //the switch seeded the new role's opening, painted through the rebuilt renderer in the new tint
                if (result.Opened)
                {
                    ReplayTranscript(convo.Messages, s.Renderer, u => s.Renderer.CommitUser(u.Split('\n')), s.Renderer.CommitBackground, s.Renderer.CommitLetter, s.Renderer.CommitImages);
                    s.Renderer.EndTurn();
                }
            }
            else
            {
                s.Renderer.CommitAnswer(result.Message ?? RoleSwitchFailed, SystemTone.Fail);
            }
            return false;
        }
        if (trimmed == "/model" || trimmed.StartsWith("/model ", StringComparison.Ordinal))
        {
            //one body for both entries, what the two sites used to duplicate lives in HandleModelCommand and what stays here only this site can do
            if (HandleModelCommand(trimmed, s.Renderer, s.Renderer.CommitAnswer, out var notice, out var effortNotice))
            {
                s.Ctx?.RecordUsedTokens(null);   //the old figure describes a pairing that is gone
                //no renderer swap here, a model change never touches roleName or RoleForTint and Refresh alone repaints the mismatch chip
                s.Refresh();
                s.Renderer.CommitAnswer(notice ?? CommandText.ModelLine(modelName));
                if (effortNotice is not null) s.Renderer.CommitAnswer(effortNotice);   //the switch's line first, then the level it carries
                //check the context fit at the switch, an over-budget history should be compactable before the user sends a message
                MaybeWarnContextFit(s.Renderer);
            }
            return false;
        }
        if (trimmed == "/effort" || trimmed.StartsWith("/effort ", StringComparison.Ordinal))
        {
            var arg = trimmed.Length > 7 ? trimmed[7..].Trim() : "";
            if (HandleEffortCommand(arg) is { } line)
            {
                s.Renderer.CommitAnswer(line);
                s.Refresh();   //the footer's level chip must reflect the switch at once
            }
            return false;
        }
        //a skill typed by its name runs a turn on its own record, the echo being the typed line, ahead of the net that answers an argument
        if (MatchSkill(trimmed) is { } invoked)
        {
            if (FirstPathRow(invoked.Skill) is { } pathRow) s.Renderer.CommitSystem(pathRow);
            Watch? typedWatch;
            lock (s.Gate) typedWatch = _watch;
            typedWatch?.Typed();
            var record = SkillRecord(invoked.Skill, invoked.Arg);
            await RunModelTurnAsync(s, [],
                ct => RunTurnGuardedAsync(loop, convo, record, s.Renderer, sessions, ct, s.Painter.Model, serverGone, _takeQueued), appCt);
            return false;
        }
        if (SlashGate.TryMatchCommand(trimmed, ExtensionVerbs.ReplCommand, out var extensionsArg) && extensionsArg.Trim().Length > 0)
        {
            //held like /usage, so Esc stops a repository that is slow to answer
            lock (_ctsLock) { s.TurnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
            try
            {
                foreach (var line in await ExtensionWordsAsync(trimmed, s.TurnCts!.Token, RichExtensionFace(s)) ?? []) s.Renderer.CommitAnswer(line);
            }
            finally { lock (_ctsLock) { s.TurnCts?.Dispose(); s.TurnCts = null; } }
            return false;
        }
        //a declared command with an argument no branch above took is answered here, never sent as text
        if (SlashGate.UntakenArgumentLine(trimmed, KnownCommands()) is { } untaken)
        {
            s.Renderer.CommitAnswer(untaken, SystemTone.Warn);
            return false;
        }
        string? typed = null;   //the line typed, kept beside the prompt a command sends in its place
        if (SlashGate.TryMatchCommand(trimmed, "/remember", out var rememberArg))
        {
            if (rememberArg.Length == 0)
            {
                s.Renderer.CommitAnswer(RememberUsage);
                return false;
            }
            if (!loop.Arms("memory_write"))
            {
                s.Renderer.CommitAnswer(RememberUnarmed, SystemTone.Warn);
                return false;
            }
            (typed, input) = (trimmed, CommandText.RememberPrompt(rememberArg));   //sent through the normal turn below, as if the user had typed it
        }
        if (trimmed == "/init")
        {
            EnsureInitFolder();
            (typed, input) = (trimmed, InitPrompt.For(cwd));   //sent through the normal turn below, as if the user had typed it
        }

        //a typed message reaching the model resets the watch's count, and a pause stays until /inbox lifts it
        Watch? watch;
        lock (s.Gate) watch = _watch;
        watch?.Typed();
        await RunModelTurnAsync(s, attach.Notices,
            ct => RunTurnGuardedAsync(loop, convo, convo.UserRecord(input, attach.Images, typed: typed), s.Renderer, sessions, ct, s.Painter.Model, serverGone, _takeQueued), appCt);
        return false;
    }

    //the model turn both arms share, its token the one Esc and the in-flight commands read. true when the turn kept its user record
    private async Task<bool> RunModelTurnAsync(RichState s, IReadOnlyList<ImageAttach.Notice> notices,
        Func<CancellationToken, Task<bool>> run, CancellationToken appCt)
    {
        RefreshServingBeforeTurn(s.Renderer);   //re-probe and check the context fit before the request goes out
        s.Refresh();   //the chip (or its clearing) must reach the footer before the turn streams

        //announce the notices here inside the turn so they read under the message, a refusal never reaches this body at all
        foreach (var notice in notices)
            s.Renderer.CommitSystem(notice.Text);

        lock (_ctsLock) { s.TurnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
        var turnCt = s.TurnCts.Token;
        bool turnCancelled, kept;
        deafWatch?.Arm();
        TakeCited();
        try
        {
            kept = await run(turnCt);
            turnCancelled = turnCt.IsCancellationRequested;
        }
        finally
        {
            deafWatch?.Disarm();
            lock (_ctsLock) { s.TurnCts?.Dispose(); s.TurnCts = null; }
        }
        //the reply's block has closed, and a turn that rolled back takes its links with it
        if (TakeCited() is { } cited && kept) s.Renderer.CommitCited(cited);
        _settle?.Invoke(kept);
        //name the session's folder in the tab once a turn ran to its end, a cancelled turn is not that boundary
        if (!turnCancelled) s.Painter.AltScreen.SetFinalTitle(TerminalTitle.Project(cwd));
        s.Refresh();                                   //a turn may have committed or switched branches, and tokens moved
        MaybeOfferCompact(s.Renderer, s.Ctx);           //the 85% offer goes through the warning sink and becomes a system row
        return kept;
    }
}
