using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Sandbox;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;

namespace Gatto.Roles.Audition.Work;

//what a test or a measured run sets, and no command
internal sealed record WorkOptions(Int128? Seed = null, bool Withhold = false, WorkLimits? Limits = null, string? ScratchParent = null);

//a run as its caller gets it. each NotWritten is a write's failure, in the run's folder or of the list of runs, and LastLines is the server's log when it died
internal sealed record WorkRun(RunRecord Record, string Folder, string? NotWritten, string? ListNotWritten, string LastLines = "");

//what a screen is told as a run goes. at is the turn's place among the turns so far, the ones that did not run with them
internal interface IWorkScreen
{
    //said before the model loads: the shell's own line, and the service's task will not run
    void Unreached(string line);
    void Started(WorkTurn turn, int at, int total);
    void Ended(IReadOnlyList<TurnRecord> turns, int at);
}

//what a run knows before its first turn
internal sealed record WorkSetup(RunPlace Place, string HomePath, Model Model, AuditionStamp Stamp, DateTimeOffset Started, Int128 Seed)
{
    public ThinkingLevel? Effort { get; init; }
    public string? Card { get; init; }
    public string? Unreached { get; init; }

    //asked after a turn that did not complete. a server that crashed lets its connection go some time before its process is gone, and Grace is how long that is waited for
    public Func<bool> ServerGone { get; init; } = () => false;
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(3);
}

//runs the work set on a model this machine serves, and writes the run's folder. the check is another instrument, and the two share the half that serves the model
[SupportedOSPlatform("windows")]
internal static class WorkRunner
{
    //word is the model as it was typed, null for the default one. a refusal and a server that never answered throw GattoConfigException, a stop before the first turn throws the cancel, and neither leaves a folder
    public static async Task<WorkRun> RunAsync(string homePath, string? word, ThinkingLevel? effort, IWorkScreen? screen, IProgress<AuditionProgress>? progress, CancellationToken ct,
        WorkOptions? options = null, ServeManager? manager = null, TimeSpan? readyBudget = null, EngineMarks? engineMarks = null, Func<TextWriter, IServeListener>? serveVoice = null,
        Func<TimeSpan, string>? loadingWords = null, Func<IReadOnlyList<string>, bool>? besideOthers = null, Func<string, SandboxState>? scratch = null)
    {
        var modelId = Admitted(homePath, word);
        options ??= new WorkOptions();
        scratch ??= Scratch();
        var (started, seed) = (DateTimeOffset.Now, options.Seed ?? Draw.NewSeed());
        using var place = RunPlace.Make(homePath, modelId, started, options.ScratchParent);

        //a machine that can't run a script is refused before the model's file is read
        PreflightFound found;
        try { found = await Preflight.RunAsync(place.Root, Draw.Stream(seed, "preflight"), scratch, ct); }
        catch (Exception ex) when (OfTheMachine(ex)) { throw DidNotStart(ex.Message); }
        if (found.Refusal == Refusal.Folder) throw DidNotStart(found.Line);
        if (found.Refusal == Refusal.Script)
            throw new GattoConfigException(string.Join('\n', ["this machine's PowerShell did not run a script file, so the work audition cannot run. Nothing was measured.", found.Line, .. found.Policies]));
        if (found.Unreached is { } line) screen?.Unreached(line);

        var words = new RunWords($"gatto audition {modelId}", "the work audition");
        return await AuditionRunner.ServeAndRunAsync(homePath, modelId, words, progress, ct, manager, readyBudget, engineMarks, serveVoice, loadingWords, besideOthers, async served =>
        {
            var profile = served.Model.Profile;
            //the client a session has: the connect alone is bounded, progress is asked for, and what a tool returned can't speak the model's control tokens
            using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = Timeout.InfiniteTimeSpan };
            var endpoint = new EndpointConfig($"http://127.0.0.1:{served.Port}", Context: profile.Context, ApiKey: profile.ApiKey);
            var client = new OpenAiCompatClient(http, "audition", endpoint, returnProgress: true,
                downHint: $"the server for '{modelId}' on port {served.Port} stopped answering. Run gatto serve status, then {words.Spelling} again")
            {
                Specials = () => SpecialTokenEscape.ForModelFile(profile.ActivePath, out _),
            };
            var loaded = await ServeProbe.ProbeAsync(http, endpoint.BaseUrl!, ct, profile.ApiKey);
            var setup = new WorkSetup(place, homePath, served.Model, AuditionRunner.StampFor(served.Model, loaded, served.Sha256, effort), started, seed)
            {
                Effort = effort,
                Card = served.Manager.Running(served.Model.Id)?.Device ?? profile.Device,
                Unreached = found.Unreached,
                ServerGone = () => served.ServerGone,
            };
            var run = await RunSetAsync(client, setup, screen, ct, options, scratch);
            return run.Record.End == RunEnd.ServerDied ? run with { LastLines = AuditionRunner.LogTail(served.Manager, served.Model.Id) } : run;
        });
    }

    //the tasks one after another on a client that answers. scratch makes a task's sandbox, and set is the tasks, both the product's own unless a test says
    internal static async Task<WorkRun> RunSetAsync(IChatClient client, WorkSetup setup, IWorkScreen? screen, CancellationToken ct,
        WorkOptions? options = null, Func<string, SandboxState>? scratch = null, IReadOnlyList<WorkTask>? set = null)
    {
        var run = new SetRun(client, setup, screen, ct, options ?? new WorkOptions(), scratch ?? Scratch(), set ?? WorkSet.One);
        return await run.RunAsync();
    }

    private static GattoConfigException DidNotStart(string? line) => new($"{line?.TrimEnd('.')}. Nothing was measured.");

    //a disk that is full, a file that is held, a process or a port that could not be had
    private static bool OfTheMachine(Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception;

    //the model's own id, or the refusal. the command asks it too, before it writes anything
    internal static string Admitted(string homePath, string? word)
    {
        if (!OperatingSystem.IsWindows()) throw new GattoConfigException(WorkWords.WindowsOnly);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SessionIdentity.IdVariable)))
            throw new GattoConfigException("gatto audition does not run from inside a gatto session. Run it in a terminal of its own. Nothing was measured.");

        var config = GattoConfig.Load(homePath);
        if (word is null && config.DefaultEndpoint != "local")
            throw new GattoConfigException($"the default model is the endpoint '{config.DefaultEndpoint}''s, and the work audition measures a model this machine serves. Name a local model: gatto audition <model>.");
        var modelId = word ?? config.DefaultModel ?? throw new GattoConfigException($"gatto audition <model>: no model given and no defaults.{config.DefaultEndpoint}.model set in gatto.json");
        return Model.TryLoad(Path.Combine(homePath, "models"), modelId)?.Id
            ?? throw new GattoConfigException($"no model '{modelId}' is in this home's models folder. The work audition measures a model this machine serves. Nothing was measured.");
    }

    private static Func<string, SandboxState> Scratch()
    {
        var environment = ChildEnvironment();
        return root => SandboxState.ForScratch(root, environment);
    }

    //a script file runs whatever the machine's policy says, and a call to this machine never goes to a proxy
    internal static IReadOnlyDictionary<string, string> ChildEnvironment() => new Dictionary<string, string>
    {
        ["PSExecutionPolicyPreference"] = "Bypass",
        ["NO_PROXY"] = string.Join(',', new[] { Environment.GetEnvironmentVariable("NO_PROXY"), "127.0.0.1,localhost" }.Where(v => !string.IsNullOrWhiteSpace(v))),
    };

    private sealed class WorkContext(string work, string home, SandboxState sandbox) : IToolContext
    {
        public string Cwd => work;
        public string HomePath => home;
        public IUserPrompter? Prompter => null;   //nobody is there to ask, a question gets an error for an answer
        public SandboxState? Sandbox => sandbox;
    }

    //one run of the set, and what it has so far
    private sealed class SetRun(IChatClient client, WorkSetup setup, IWorkScreen? screen, CancellationToken ct, WorkOptions options, Func<string, SandboxState> scratch, IReadOnlyList<WorkTask> set)
    {
        private readonly RunPlace _place = setup.Place;
        private readonly WorkLimits _limits = options.Limits ?? WorkLimits.Default;
        private readonly List<TurnRecord> _turns = [];
        private readonly List<GradedTask> _graded = [];
        private RunEnd _end = RunEnd.Completed;
        private string? _shell;
        private bool? _bothLoopbacks;

        public async Task<WorkRun> RunAsync()
        {
            foreach (var task in set) await TaskAsync(task);

            var record = new RunRecord(WorkSet.Number, setup.Model.Id, setup.Started, _end, setup.Stamp, _limits, _turns)
            {
                Effort = setup.Effort?.ToString().ToLowerInvariant(),
                Card = setup.Card,
                Shell = _shell,
                BothLoopbacks = _bothLoopbacks,
                Unreached = setup.Unreached,
                Scratch = _place.Root,
            };
            //the answers, written once no task can read them
            _place.Write(GradingFile.FileName, GradingFile.Text(WorkSet.Number, setup.Seed, setup.Model.Id, _graded));
            _place.Write(RunRecord.FileName, record.ToJson());
            _place.Write(ReportPage.FileName, ReportPage.Html(record));
            return new WorkRun(record, _place.Folder, _place.NotWritten, _place.WriteList());
        }

        //true once the run has nothing more to ask. a stop between two turns is a stop, and one before the first turn is no run
        private bool Over()
        {
            if (!_place.Measured) ct.ThrowIfCancellationRequested();
            if (_end == RunEnd.Completed && ct.IsCancellationRequested) _end = RunEnd.Stopped;
            return _end != RunEnd.Completed;
        }

        private void Add(TurnRecord turn)
        {
            _turns.Add(turn);
            screen?.Ended(_turns, _turns.Count - 1);
        }

        private void NotRun(WorkTask task, string? line)
        {
            foreach (var turn in task.Turns) Add(new TurnRecord(turn.Id, turn.Label, WorkOutcome.NotRun) { Line = line });
            _graded.Add(new GradedTask(task.Id, new Dictionary<string, string>(), [.. task.Turns.Select(t => new GradedTurn(t.Id, t.Label, null, []))]));
        }

        private async Task TaskAsync(WorkTask task)
        {
            if (Over())
            {
                NotRun(task, null);
                return;
            }
            if (task is W4Calendar && setup.Unreached is { } unreached)
            {
                NotRun(task, unreached);
                return;
            }

            var folder = Path.Combine(_place.Root, task.Id);
            var work = Path.Combine(folder, "work");
            var services = new WorkServices(setup.Seed);
            SandboxState? state = null;
            try
            {
                WorkInstance instance;
                try
                {
                    Directory.CreateDirectory(work);
                    Directory.CreateDirectory(Path.Combine(folder, "tmp"));
                    state = scratch(folder);
                    //never outside the sandbox. with nothing measured yet that refuses the run, and later it costs this task alone
                    if (!state.TurnOn("audition"))
                    {
                        if (!_place.Measured) throw DidNotStart(state.DidNotStart);
                        NotRun(task, state.DidNotStart);
                        return;
                    }
                    instance = task.Arrange(work, services.Stream(task.Id), services, options.Withhold);
                }
                catch (Exception ex) when (OfTheMachine(ex))
                {
                    if (!_place.Measured) throw DidNotStart(ex.Message);
                    NotRun(task, ex.Message);
                    return;
                }
                _bothLoopbacks = services.Calendar?.BothLoopbacks ?? _bothLoopbacks;
                await AskAsync(task, instance, folder, work, state);
            }
            finally
            {
                services.Dispose();
                state?.Dispose();
                RunPlace.Remove(folder);
            }
        }

        //one conversation for the task, on the loop a session of the default seat runs
        private async Task AskAsync(WorkTask task, WorkInstance instance, string folder, string work, SandboxState state)
        {
            var (model, profile) = (setup.Model, setup.Model.Profile);
            var role = setup.Effort is { } effort ? RoleFile.Default with { ThinkingRequested = effort } : RoleFile.Default;
            var comp = RoleComposition.Compose(role, model, contextFiles: [], endpointThinkingMap: null, modelName: model.Id, os: OsWords.Name(), sessionId: null, cwd: work, guideLine: null, date: DateTime.Today);
            var tools = AuditionRunner.StandardTools();
            var hooks = new HookBus();
            hooks.On(HookEvent.ToolCall, new ScratchBoundary(folder, shell: false).CheckAsync);
            var loop = new AgentLoop(client, tools, hooks, new WorkContext(work, setup.HomePath, state), model.Id, comp.Sampling, comp.ThinkingBody, setup.Stamp.Context,
                promptSuffix: comp.ThinkingSuffix, reasoningHistory: profile.ReasoningHistory);
            var convo = new Conversation(comp.SystemText);
            var shell = new CheckShell(state, work);
            _shell = shell.Shell;

            List<GradedTurn> graded = [];
            for (var i = 0; i < task.Turns.Count; i++)
            {
                var turn = task.Turns[i];
                if (Over() || (i > 0 && _turns[^1].Outcome != WorkOutcome.Done))
                {
                    Add(new TurnRecord(turn.Id, turn.Label, _end == RunEnd.Completed ? WorkOutcome.NotAsked : WorkOutcome.NotRun));
                    graded.Add(new GradedTurn(turn.Id, turn.Label, null, []));
                    continue;
                }
                screen?.Started(turn, _turns.Count, set.Sum(t => t.Turns.Count));
                _place.Measured = true;
                graded.Add(await TurnAsync(task, instance, i, work, loop, convo, shell, [.. tools.Specs().Select(s => s.Name)]));
            }
            _graded.Add(new GradedTask(task.Id, instance.Drawn, graded));
            _place.Write(RunRecord.Conversation(task.Id), string.Concat(convo.Messages.Select(m => SessionStore.ChatJson(m) + "\n")));
        }

        private async Task<GradedTurn> TurnAsync(WorkTask task, WorkInstance instance, int i, string work, AgentLoop loop, Conversation convo, CheckShell shell, IReadOnlyList<string> advertised)
        {
            var (turn, start) = (task.Turns[i], convo.Messages.Count);
            //a cut cancels the turn's own source and never the caller's, which is how the two are told apart
            using var own = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var dog = new WorkWatchdog(_limits, own);
            var texts = new RoundTexts(dog);
            var wall = Stopwatch.StartNew();
            var (ended, error) = await AskAsync(loop, convo, instance.Briefs[i], texts, own);
            wall.Stop();
            dog.Dispose();   //its clock ends with the turn, the copy and the check take time of their own
            texts.EndRound();

            var gone = ended.Outcome != TurnOutcome.Completed && await ServerGoneAsync(wait: dog.Stop == WorkStop.None && error is not GattoHttpStatusException);
            ChatMessage[] messages = [.. convo.Messages.Skip(start).Select(Unmarked)];
            var left = _place.Keep(turn.Id, work, _limits.CopyBytes);
            var (check, broke) = await CheckAsync(task, instance, i, work, messages, shell);

            //the loop calls a reply the server ended for length completed, and the model had not ended it
            var whole = ended.Outcome == TurnOutcome.Completed && ended.FinishReason != "length";
            var (outcome, line) = whole && check is not null ? (check.Done ? WorkOutcome.Done : WorkOutcome.NotDone, null)
                : gone ? (WorkOutcome.Failed, "the server stopped")
                : ct.IsCancellationRequested ? (WorkOutcome.Stopped, null)
                : whole ? (WorkOutcome.Failed, broke)
                : dog.Stop != WorkStop.None ? (WorkOutcome.Cut, null)
                : (WorkOutcome.Failed, error is null ? "the reply was cut short" : WorkFiles.Short(error.Message, 300));
            if (gone) _end = RunEnd.ServerDied;
            else if (outcome == WorkOutcome.Stopped) _end = RunEnd.Stopped;

            var decided = outcome is WorkOutcome.Done or WorkOutcome.NotDone;
            var clock = outcome == WorkOutcome.Cut && dog.Stop is WorkStop.Stall or WorkStop.Tool;
            var record = new TurnRecord(turn.Id, turn.Label, outcome)
            {
                Cut = outcome == WorkOutcome.Cut ? dog.Stop : null,
                Waited = clock ? dog.Waited : null,
                CutCall = clock && dog.Stop == WorkStop.Tool && texts.Started is { } call ? CutCall.Of(call) : null,
                Line = line,
                FailedLine = outcome == WorkOutcome.NotDone ? check!.FailedLine : null,
                DidNotRun = outcome == WorkOutcome.NotDone && check!.DidNotRun,
                Disk = decided ? null : TurnRecord.DiskLine(check),
                LastMessage = Transcript.FinalAnswer(messages) is { Length: > 0 } last ? last : null,
                Transcript = RunRecord.Conversation(task.Id),
                Measures = Measures.Of(messages, dog, wall.Elapsed),
                Readings = texts.Found(Readings.Cycle(Transcript.AllCalls(messages))),
                //what a turn never did, and what it ended on, is known of a turn that ended by itself
                Shapes = [.. Grader.ShapesOf(messages, ended, advertised, invented: false).Where(s => decided || s is not (FailureShape.IgnoredError or FailureShape.NoToolCall)), .. check?.Shapes ?? []],
                Notes = [.. check?.Notes ?? [], .. left],
            };
            foreach (var (name, text) in check?.Files ?? new Dictionary<string, string>()) _place.Write(RunRecord.Artifacts(turn.Id) + name, text);
            Add(record);
            return new GradedTurn(turn.Id, turn.Label, instance.Briefs[i], check?.Found ?? [], record.Disk, check?.Files?.Keys.ToArray());
        }

        //the mark on a reply that was cut is the loop's, and what the model said is read without it
        private static ChatMessage Unmarked(ChatMessage m) =>
            m is { Role: "assistant", Content: { } text } && text.EndsWith(TurnLines.TruncatedMark, StringComparison.Ordinal) ? m with { Content = text[..^TurnLines.TruncatedMark.Length] } : m;

        //the loop's own end of the turn, with what it threw when it threw
        private static async Task<(TurnResult Ended, Exception? Error)> AskAsync(AgentLoop loop, Conversation convo, string brief, RoundTexts texts, CancellationTokenSource own)
        {
            try { return (await loop.RunTurnAsync(convo, brief, texts, own.Token), null); }
            catch (Exception ex) { return (new TurnResult(own.IsCancellationRequested ? TurnOutcome.Cancelled : TurnOutcome.Truncated, null, null, 0, null), ex); }
        }

        private async Task<bool> ServerGoneAsync(bool wait)
        {
            var since = Stopwatch.StartNew();
            while (!setup.ServerGone())
            {
                if (!wait || since.Elapsed >= setup.Grace || ct.IsCancellationRequested) return false;
                await Task.Delay(50, CancellationToken.None);
            }
            return true;
        }

        //never after the user's stop, and under the user's token alone: a cut has cancelled the turn's. what a check throws is no finding about the model
        private async Task<(WorkCheck? Check, string? Broke)> CheckAsync(WorkTask task, WorkInstance instance, int i, string work, IReadOnlyList<ChatMessage> messages, CheckShell shell)
        {
            if (ct.IsCancellationRequested) return (null, null);
            try { return (await task.CheckAsync(instance, i, work, messages, shell, ct), null); }
            catch (Exception) when (ct.IsCancellationRequested) { return (null, null); }
            catch (Exception ex) { return (null, WorkFiles.Short(ex.Message, 300)); }
        }
    }
}
