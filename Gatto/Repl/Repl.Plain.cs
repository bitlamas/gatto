using Gatto.Core.Session;
using Gatto.Repl.Commands;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render;
using Gatto.Repl.Render.Chrome;
using Gatto.Terminal;

namespace Gatto.Repl;

//the plain face, for a terminal the rich surface cannot drive
public sealed partial class Repl
{
    //a restored background end prints its head line as gatto's own line. the plain face has no block to fold the output in
    private void PlainBackgroundEcho(Gatto.Core.Client.ChatMessage end) =>
        Console.WriteLine($"\n{_glyphs.Notice} " + TermText.Sanitize(Gatto.Core.Tools.BackgroundTasks.HeadOf(end.Content)));

    //the width a block is drawn at here
    private static int PlainWidth()
    {
        try { if (Console.WindowWidth > 20) return Console.WindowWidth; } catch { }   //no console, so the 80 default stands
        return 80;
    }

    //plain loop
    private async Task<int> RunPlainAsync(CancellationToken appCt)
    {
        Console.WriteLine(Cats.For(roleAvatar, glyphs: _glyphs));
        //the plain banner joins with Dot, the same separator as every other row
        var sep = $" {_glyphs.Dot} ";
        Console.WriteLine($"gatto{sep}{(DisplayRole() is { } shown ? shown + sep : "")}{Gatto.Core.Models.ServedModelName.Display(modelName)}{sep}v{Gatto.Core.GattoVersion.String}");
        Console.WriteLine("(/quit to exit, /new to reset, Ctrl+C aborts a turn)");
        //the note the rich banner carries at its edge, a line of its own here, where no row can be taken back
        if (memoryAside is not null) Console.WriteLine($"{_glyphs.Notice} " + memoryAside.Text);
        if (updateNotice is { } update) Console.WriteLine($"{_glyphs.Notice} gatto " + update.Text);   //no banner row beside it here, so the line names gatto again
        if (cloudNotice is not null) Console.WriteLine($"{_glyphs.Notice} " + cloudNotice);
        if (servedNotice is not null) Console.WriteLine($"{_glyphs.Notice} " + servedNotice);
        foreach (var w in LaunchWarningsNow()) Console.WriteLine($"{_glyphs.Notice} " + TermText.Sanitize(w));   //an extension's error text reaches this list, so strip it like OnWarning does
        if (sandboxNotice is not null) Console.WriteLine($"{_glyphs.Notice} " + sandboxNotice);
        if (wildNotice is not null) Console.WriteLine($"{_glyphs.Notice} " + wildNotice);
        if (inbox) Console.WriteLine($"{_glyphs.Notice} inbox not opened, the plain face has no inbox");   //said once, a silent non-arm would read as an open inbox

        var renderer = new PlainRenderer(reasoning, _glyphs);
        //the resumedFrom flag on its own still prints the marker, a compact-then-quit session has no turns to replay
        if (resumedFrom is not null)
        {
            Console.WriteLine($"(resumed from {resumedFrom})");
            if (resumeLine is not null) Console.WriteLine(resumeLine);
            _usageState.SeedFrom(convo.Messages);   //the last reply's cut, so the first request keeps the prefix the server last read
            ReplayTranscript(convo.Messages, renderer, u => Console.WriteLine("\n> " + u), PlainBackgroundEcho, echoImages: m => Console.WriteLine(PlainRenderer.ImageLine(m, _glyphs)));
            Console.WriteLine();
        }
        else if (SeedFirstMessage(convo, firstMessage))
            ReplayTranscript(convo.Messages, renderer, u => Console.WriteLine("\n> " + u), PlainBackgroundEcho, echoImages: m => Console.WriteLine(PlainRenderer.ImageLine(m, _glyphs)));
        //plain prints subagent progress as a bracketed line like its [tool] rows, and the sink is a one-slot holder filled once a renderer exists
        if (subagentProgressSink is { Length: > 0 })
            subagentProgressSink[0] = m => Console.WriteLine("[agent] " + m);
        if (citedSink is { Length: > 0 }) citedSink[0] = KeepCited;
        CancellationTokenSource? turnCts = null;
        Console.CancelKeyPress += (_, e) =>
        {
            lock (_ctsLock)
            {
                if (turnCts is not null)
                {
                    e.Cancel = true;            //first Ctrl+C aborts the turn and keeps the REPL
                    try { turnCts.Cancel(); } catch (ObjectDisposedException) { }
                }
                else Gatto.Core.Tools.ShellChildren.EndAll();   //that exit runs no hook, and on Linux what a command left running would stay
            }
            //with no turn in flight Ctrl+C keeps its default, the process exits
        };

        var firstLine = true;
        while (!appCt.IsCancellationRequested)
        {
            if (firstLine) Ready();
            Console.Write("\n> ");
            var line = Console.ReadLine();
            if (line is null) break;
            //a byte order mark that opens piped stdin is the encoder's and not the user's, so it never reaches the model or hides a command
            if (firstLine && line.Length > 0 && line[0] == (char)0xFEFF) line = line[1..];
            firstLine = false;
            if (line.Trim().Length == 0) continue;
            if (!Console.IsInputRedirected) Typed();   //a piped line was written by a program, so only a terminal's line counts the update note as seen

            line = SlashAliases.Resolve(line);
            //both faces call this gate before the command chain and before the send, so a mistyped command is refused in one place
            var gate = SlashGate.GateSlash(line, KnownCommands());
            if (gate.Refused)
            {
                Console.WriteLine(gate.Refusal);
                continue;
            }
            if (NoTerminalRefusal(line) is { } unattended)
            {
                Console.WriteLine(unattended);
                continue;
            }
            line = gate.Text;
            var trimmedLine = gate.Literal ? "" : line.Trim();

            if (trimmedLine == "/quit") break;
            if (trimmedLine == "/help")
            {
                Console.WriteLine(SlashCommands.RenderPlain(KnownCommands()));
                continue;
            }
            if (trimmedLine == "/new")
            {
                var (next, compose) = NextSession();
                var composed = compose();              //rereads the context files, so a reset picks up any edits, and names the session it starts
                convo = new Conversation(composed.Text, baseline: composed.Baseline);
                convo.SetGattoRole(roleName);          //every record after a reset carries the running role, as the launch's do
                if (next is not null) sessions?.StartNew(next);   //the next save starts a new session file and leaves the old transcript alone
                sessionName = null;                    //the name belongs to the session /new ends
                _offered = false;                      //a fresh session, so the 85% offer can fire again
                _usageState.Clear();                   //the old usage reading describes the conversation that just ended
                loop.ResetStripWarning();              //a fresh session reports its own first leak
                loop.ResetAutoCompact();               //a fresh session may auto-compact again
                newSession?.Invoke();                  //and a gate keeps nothing of the session that ended
                _skillPathsSaid.Clear();               //a skill outside the home is named again
                if (SeedFirstMessage(convo, firstMessage))
                    ReplayTranscript(convo.Messages, renderer, u => Console.WriteLine("\n> " + u), PlainBackgroundEcho, echoImages: m => Console.WriteLine(PlainRenderer.ImageLine(m, _glyphs)));
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/wild", out var wildArg))
            {
                foreach (var said in HandleWild(wildArg)) Console.WriteLine(said);
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/sandbox", out var sandboxArg))
            {
                Console.WriteLine(HandleSandbox(sandboxArg));
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/save", out var saveArg))
            {
                Console.WriteLine(HandleSave(saveArg));
                continue;
            }
            if (trimmedLine == "/safe")
            {
                Console.WriteLine(HandleSafe());
                continue;
            }
            if (trimmedLine == "/login")
            {
                Console.WriteLine(await LoginLineAsync(appCt));
                continue;
            }
            if (trimmedLine == "/logout")
            {
                Console.WriteLine(LogoutLine());
                continue;
            }
            if (trimmedLine == "/usage")
            {
                var (sentence, figures) = await UsageAnswerAsync(true, Console.WriteLine, appCt);
                if (figures is null) Console.WriteLine(sentence);
                else foreach (var row in UsageReport.Rows(figures, PlainWidth(), new Theme(TermCaps.Plain), _glyphs)) Console.WriteLine(row.Visible);
                continue;
            }
            if (trimmedLine == "/context")
            {
                var rows = await ContextRowsAsync(PlainWidth(), new Theme(TermCaps.Plain), appCt);
                if (rows is null) Console.WriteLine(ContextUnavailable);
                else foreach (var row in rows) Console.WriteLine(row.Visible);
                continue;
            }
            //the plain face never arms a registry, so it has no task to list or end
            if (trimmedLine == "/tasks")
            {
                Console.WriteLine($"{_glyphs.Notice} {NoBackgroundTasks}");
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/tasks", out var tasksArg) && tasksArg.Trim().StartsWith("kill", StringComparison.Ordinal))
            {
                Console.WriteLine($"{_glyphs.Notice} no background task {TermText.Sanitize(tasksArg.Trim()[4..].Trim())}");
                continue;
            }
            if (trimmedLine == "/tools")
            {
                //sanitize each row, a tool name and description can come from an extension script, which is not gatto's text
                foreach (var row in RenderToolsList().Split('\n'))
                    Console.WriteLine(TermText.Sanitize(row));
                continue;
            }
            if (trimmedLine == "/skills")
            {
                foreach (var row in SkillsLines()) Console.WriteLine(row);
                continue;
            }
            if (trimmedLine == "/extensions")
            {
                foreach (var row in ExtensionsPanel.PlainLines(listExtensions?.Invoke() ?? [], _glyphs)) Console.WriteLine(row);
                if (extensionCommands?.RecordNote() is { } note) Console.WriteLine(note);
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/permissions", out var permArg))
            {
                //sanitizing drops newlines, so split the rows first, and the listing re-emits stored grant text from model-authored arguments
                foreach (var l in HandlePermissions(permArg).Split('\n'))
                    Console.WriteLine(TermText.Sanitize(l));
                continue;
            }
            if (MatchRegistered(trimmedLine) is { } reg)
            {
                await AnswerRegisteredAsync(reg.Row, reg.Arg, l => Console.WriteLine(l.Text), null, appCt);
                continue;
            }
            if (trimmedLine == "/compact")
            {
                lock (_ctsLock) { turnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt); }
                var ok = false;
                try { ok = await HandleCompactAsync(renderer, turnCts.Token); }
                finally
                {
                    lock (_ctsLock) { turnCts?.Dispose(); turnCts = null; }
                    Console.WriteLine();
                }
                if (ok) Console.WriteLine(CompactedLine());
                continue;
            }
            if (SlashGate.TryMatchCommand(trimmedLine, "/name", out var nameArg))
            {
                if (NameCommand(nameArg) is { } answer) Console.WriteLine($"{_glyphs.Notice} " + answer);
                continue;
            }
            if (trimmedLine == "/role" || trimmedLine.StartsWith("/role ", StringComparison.Ordinal))
            {
                var arg = trimmedLine.Length > 5 ? trimmedLine[5..].Trim() : "";
                var result = ApplyRoleSwitch(convo, switchRole, arg, roleName);
                if (result.Success && result.ModelName is not null)
                {
                    roleName = result.RoleName;
                    modelName = result.ModelName!;
                    thinkingName = result.ThinkingName;   //null when the new role has no map, which hides the chip
                    roleAvatar = result.RoleAvatar;
                    firstMessage = result.FirstMessage;
                }
                Console.WriteLine(result.Success ? CommandText.RoleLine(roleName) : result.Message);
                if (result.Opened)   //the switch seeded the new role's opening, so it alone is painted
                    ReplayTranscript(convo.Messages, renderer, u => Console.WriteLine("\n> " + u), PlainBackgroundEcho, echoImages: m => Console.WriteLine(PlainRenderer.ImageLine(m, _glyphs)));
                continue;
            }
            if (trimmedLine == "/model" || trimmedLine.StartsWith("/model ", StringComparison.Ordinal))
            {
                //the same body the rich dispatch runs, this site keeps its own sink and control-flow keyword, there is no chrome to refresh here
                if (HandleModelCommand(trimmedLine, renderer, l => Console.WriteLine(l.Text), out var notice, out var effortNotice))
                {
                    Console.WriteLine(notice ?? CommandText.ModelLine(modelName));
                    if (effortNotice is not null) Console.WriteLine(effortNotice);
                    //the context-fit check runs at the switch itself, so the warning appears before the next send
                    MaybeWarnContextFit(renderer);
                }
                continue;
            }
            if (trimmedLine == "/effort" || trimmedLine.StartsWith("/effort ", StringComparison.Ordinal))
            {
                var arg = trimmedLine.Length > 7 ? trimmedLine[7..].Trim() : "";
                if (HandleEffortCommand(arg) is { } effortLine) Console.WriteLine(effortLine);
                continue;
            }
            //a skill typed by its name runs the turn below on its own record, ahead of the net that answers an argument
            var invoked = MatchSkill(trimmedLine);
            if (invoked is { } named && FirstPathRow(named.Skill) is { } pathRow) Console.WriteLine($"{_glyphs.Notice} {pathRow}");
            if (await ExtensionWordsAsync(trimmedLine, appCt, PlainExtensionFace()) is { } extensionRows)
            {
                foreach (var row in extensionRows.SelectMany(r => r.PlainRows(_glyphs, 0))) Console.WriteLine(row);
                continue;
            }
            //a declared command with an argument no branch above took is answered here, never sent as text
            if (invoked is null && SlashGate.UntakenArgumentLine(trimmedLine, KnownCommands()) is { } untaken)
            {
                Console.WriteLine(untaken);
                continue;
            }
            string? typed = null;   //the line typed, kept beside the prompt a command sends in its place
            if (SlashGate.TryMatchCommand(trimmedLine, "/remember", out var rememberArg))
            {
                if (rememberArg.Length == 0)
                {
                    Console.WriteLine(RememberUsage);
                    continue;
                }
                if (!loop.Arms("memory_write"))
                {
                    Console.WriteLine(RememberUnarmed);
                    continue;
                }
                (typed, line) = (trimmedLine, CommandText.RememberPrompt(rememberArg));   //the prompt goes through the normal turn below, as if typed
            }
            if (trimmedLine == "/init")
            {
                EnsureInitFolder();
                (typed, line) = (trimmedLine, InitPrompt.For(cwd));   //the prompt goes through the normal turn below, as if typed
            }

            RefreshServingBeforeTurn(renderer);   //re-probe the server and check the context fit before the request is sent

            lock (_ctsLock)
            {
                turnCts = CancellationTokenSource.CreateLinkedTokenSource(appCt);
            }
            renderer.BeginTurn();   //reset the hide-reasoning state, a Ctrl+C mid-reasoning must not leave it set
            TakeCited();
            var kept = false;
            try
            {
                var record = invoked is { } run ? SkillRecord(run.Skill, run.Arg) : convo.UserRecord(line, typed: typed);
                kept = await RunTurnGuardedAsync(loop, convo, record, renderer, sessions, turnCts.Token, serverGone: serverGone);
            }
            finally
            {
                lock (_ctsLock)
                {
                    turnCts?.Dispose();
                    turnCts = null;
                }
                Console.WriteLine();
            }
            //the plain face has no click, so its row names every link
            if (TakeCited() is { } cited && kept)
                Console.WriteLine($"{_glyphs.Notice} {CitedItem.Head}{string.Join($" {_glyphs.Dot} ", cited.Select(CitedItem.Drawn))}");
            MaybeOfferCompact(renderer);
        }
        return 0;
    }
}
