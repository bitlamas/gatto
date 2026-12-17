using System.Diagnostics;
using Gatto.Core;
using Gatto.Core.Acquire;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Session;
using Gatto.Core.Tools;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;

namespace Gatto.Roles.Audition;

//two engine failures a screen must tell apart, one before the model loaded and one mid-battery, and neither widens the verdict past CouldNotRun
internal enum AuditionStumbleKind
{
    //the recorded pid was gone before the server ever answered
    ExitedWhileLoading,

    //the battery was running and the connection failed with the pid already gone, a live server's hiccup must not read as a death
    StoppedMidCheck,
}

//a pass is a measurement only if the stamp names the build, the sampling and the server that served it, from its own build_info
internal sealed record AuditionStamp(string GattoBuild, string ModelFileName, string? Quant,
    int Context, string SamplingNote, string ThinkingNote = "", string? Server = null,
    //the repo id read off the measured profile, a badge without one is invisible on the shelf. null when the model came off disk and has no repo
    string? RepoId = null,
    string? Sha256 = null);   //the hash of the bytes measured, null when the file could not be read, and then the record carries no key

//wall clock and decode rate are evidence and never decide the verdict, a slow model can still pass
internal sealed record AuditionVerdict(bool Pass, bool Disqualified,
    IReadOnlyList<AuditionTaskResult> Tasks, AuditionStamp Stamp,
    TimeSpan WallClock, double? DecodeTokS,
    //the folder holding each task's conversation, null when it could not be written, so a failed check can be read and not only believed
    string? Transcripts = null,
    //one cold read of the prefix a session in this home sends, both null when it was not handed in or the read failed
    int? PrefixTokens = null, double? PrefillTokS = null,
    //the other servers of ours live when the run began, null when it ran alone
    IReadOnlyList<string>? Beside = null)
{
    //the tally both the report and the wizard read, M counts the tasks that ran and a skipped task is neither pass nor failure
    public (int Passed, int Ran) Tally()
    {
        var ran = Tasks.Count - Tasks.Count(t => t.Skipped);
        return (ran - Tasks.Count(t => t.Failed), ran);
    }
}

//what a session in the home sends before its first turn, handed in as data so the check needs no part of the launch
internal sealed record SessionPrefix(string SystemText, IReadOnlyList<ToolSpec> Tools);

//how the half that serves the model names the run it serves: the command as it was typed, and the instrument
internal sealed record RunWords(string Spelling, string Run);

//a server that answers, and what was learned on the way to it
internal sealed record Served(Model Model, ServeManager Manager, int Port, string? Sha256, IReadOnlyList<string> Others)
{
    //the recorded pid is gone, which an ordinary connection error from a live server is not
    public bool ServerGone => Manager.Running(Model.Id) is null;
}

//the check drives gatto's real loop, a copy would only measure the copy. the offer binds to RunAsync, RunBatteryAsync is the injectable half beneath it
internal static class AuditionRunner
{
    //the pass mark is 4 of 5, a threshold chosen after seeing results is not a threshold
    public const int PassThreshold = 4;

    private sealed class ScratchContext(string cwd, string home) : IToolContext
    {
        public string Cwd => cwd;
        public string HomePath => home;
        //null by design, nobody is present to answer. a task that asks a question gets the loop's no-prompter error, a result rather than a hang
        public IUserPrompter? Prompter => null;
    }

    //summed over the rounds rather than averaged, and taken from the server's own timings (a wall clock rate would fold prefill in)
    private static double? DecodeRate(IEnumerable<ChatMessage> messages) =>
        Gatto.Core.Client.ServerTimings.DecodeRate(messages.Select(m => m.Timings));

    //resolves the model, ensures a server, runs the battery, leaves the machine as found. a harness failure throws GattoConfigException, and the model is not blamed
    public static Task<AuditionVerdict> RunAsync(string homePath, string modelId,
        IProgress<AuditionProgress>? progress, CancellationToken ct, EngineMarks? engineMarks = null,
        Func<TextWriter, IServeListener>? serveVoice = null,
        Func<TimeSpan, string>? loadingWords = null, SessionPrefix? prefix = null,
        Func<IReadOnlyList<string>, bool>? besideOthers = null)
        => RunAsync(homePath, modelId, progress, ct, manager: null, readyBudget: null,
            engineMarks: engineMarks, serveVoice: serveVoice, loadingWords: loadingWords, prefix: prefix,
            besideOthers: besideOthers);

    //ten minutes for a server to become ready, a shorter budget would fail a slow load and the verdict would blame the model
    internal static readonly TimeSpan ReadyBudget = TimeSpan.FromMinutes(10);

    //when the wizard asks whether to keep waiting, five minutes since an ask costs one Enter, and no screen quotes the number
    internal static readonly TimeSpan LoadAskAfter = TimeSpan.FromMinutes(5);

    //the run stops as soon as the pass mark is out of reach, and a disqualified run is decided at any score
    private static bool VerdictDecided(int failures, bool disqualified) =>
        disqualified || failures > Battery.Tasks.Count - PassThreshold;

    //the two ways a run is cut, a token cap and a stall, kept apart for the report to name the culprit
    private static FailureShape ShapeOf(StopReason reason) => reason switch
    {
        StopReason.TokenCap => FailureShape.StoppedAtCap,
        StopReason.Silence => FailureShape.Stalled,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "not a cut"),
    };

    //the manager and the budget are the seams a test drives through
    internal static Task<AuditionVerdict> RunAsync(string homePath, string modelId,
        IProgress<AuditionProgress>? progress, CancellationToken ct,
        ServeManager? manager, TimeSpan? readyBudget, EngineMarks? engineMarks = null,
        Func<TextWriter, IServeListener>? serveVoice = null,
        Func<TimeSpan, string>? loadingWords = null, SessionPrefix? prefix = null,
        Func<IReadOnlyList<string>, bool>? besideOthers = null)
    {
        var words = new RunWords($"gatto audition {modelId} --lite", "the check");
        return ServeAndRunAsync(homePath, modelId, words, progress, ct, manager, readyBudget, engineMarks, serveVoice, loadingWords, besideOthers, async served =>
        {
            var model = served.Model;
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };  //the client shape every gatto call site uses
            //the profile's key, since a server started with one refuses /props and every task without it
            var endpoint = new EndpointConfig($"http://127.0.0.1:{served.Port}",
                Context: model.Profile.Context, ApiKey: model.Profile.ApiKey);
            //name the runner's own endpoint in the down hint, the generic network/base_url advice points at things this endpoint does not have
            var client = new OpenAiCompatClient(http, "audition", endpoint,
                downHint: $"the server for '{modelId}' on port {served.Port} stopped answering. "
                          + $"Run gatto serve status, then {words.Spelling} again");

            var loaded = await ServeProbe.ProbeAsync(http, endpoint.BaseUrl!, ct, model.Profile.ApiKey).ConfigureAwait(false);
            //the model's own thinking entry at the effort a plain launch uses, measuring the template default would measure a setup the user never runs
            var (thinkingBody, thinkingSuffix) = Thinking.ResolveEntry(model.Profile.Thinking, EffortFor(model));
            try
            {
                var verdict = await RunBatteryAsync(client, homePath, modelId,
                    StampFor(model, loaded, served.Sha256), progress, ct,
                    //pass the model's own reasoning_history, the default would measure a heavier setup than the model actually runs
                    reasoning: model.Profile.ReasoningHistory, sampling: model.Profile.Sampling,
                    thinkingBody: thinkingBody, promptSuffix: thinkingSuffix, prefix: prefix).ConfigureAwait(false);
                return served.Others.Count > 0 ? verdict with { Beside = served.Others } : verdict;
            }
            catch (GattoConnectionException) when (served.ServerGone)
            {
                //the condition is the recorded pid being gone, an ordinary connection error from a live server must not be caught here
                throw new AuditionStumbleException(
                    $"the server for '{modelId}' stopped while the check was running. Nothing was "
                    + $"measured, and this says nothing about the model." + LogTail(served.Manager, model.Id),
                    AuditionStumbleKind.StoppedMidCheck, served.Manager.RecentLogLines(model.Id, TailLines));
            }
        });
    }

    //finds or starts the model's server, hands it to the run once it answers, and leaves the machine as found. the words for a serve failure come from the caller, passing none reads no sentence
    internal static async Task<T> ServeAndRunAsync<T>(string homePath, string modelId, RunWords words,
        IProgress<AuditionProgress>? progress, CancellationToken ct,
        ServeManager? manager, TimeSpan? readyBudget, EngineMarks? engineMarks,
        Func<TextWriter, IServeListener>? serveVoice, Func<TimeSpan, string>? loadingWords,
        //asked with the other servers' ids when any is live, null refuses as no one is there to ask
        Func<IReadOnlyList<string>, bool>? besideOthers, Func<Served, Task<T>> run)
    {
        var marks = engineMarks ?? EngineMarks.Unicode;
        var config = GattoConfig.Load(homePath);
        var model = Model.Load(Path.Combine(homePath, "models"), modelId);   //throws GattoConfigException

        RequireModelOnDisk(model, modelId, homePath);

        manager ??= new ServeManager(homePath, config.LlamaServer ?? "");

        //the others are read once, before the model's own, and asked about whether the model is down or its server is reused
        List<string> others = [.. manager.Running().Select(r => r.Model).Where(m => !string.Equals(m, model.Id, StringComparison.Ordinal))];
        if (others.Count > 0)
        {
            var held = HeldWords.Of(others);
            //with no one to ask, refuse before any spawn, a measurement beside another server is one nobody agreed to
            if (besideOthers is null)
                throw new GattoConfigException(
                    (held.Plural ? $"{held.Text} are the running servers" : $"{held.Text} is the running server")
                    + $", so {words.Run} for '{modelId}' could not start "
                    + $"one. Nothing was measured, and this says nothing about the model.");
            if (!besideOthers(others)) throw new GattoConfigException("nothing was measured");
        }

        //the model's own server is reused when it is up, by the id its folder spells
        var own = manager.Running(model.Id);
        if (own is not null)
            progress?.Report(AuditionProgress.Reusing($"using the server already running for {own.Model}"));
        var stopAfter = own is null;

        //after the refusal, so a refused run reads nothing, and before the spawn, so the read never competes with the server's load
        var sha256 = await LiveKeyOrReadAsync(homePath, modelId, model, progress, ct).ConfigureAwait(false);

        if (stopAfter)
        {
            //starting a server on someone's machine is not a silent act, this note comes before the spawn
            progress?.Report(AuditionProgress.Note($"starting {modelId}{marks.Ellipsis}"));
            //with no card named, a start reads its token only once the process is up
            ct.ThrowIfCancellationRequested();

            //capture llama-server's output, a death during load needs its last words. the still-loading advice is dropped, the readiness wait below answers that properly
            var startLog = new StringWriter();
            var code = await manager.StartAsync(
                model, serveVoice?.Invoke(startLog) ?? NullServeListener.Instance, ct).ConfigureAwait(false);
            if (code != 0)
                throw new GattoConfigException(StartRefused(modelId, startLog.ToString(), marks));

            //the throw stays outside the try/finally, a refused start never spawned anything and stopping it would kill a session this run did not start
        }

        try
        {
            await RequireReadyAsync(manager, model, modelId, words, stopAfter,
                readyBudget ?? ReadyBudget, progress, loadingWords, ct).ConfigureAwait(false);

            //the record's port, which a start moves off a held profile port
            var port = manager.Running(model.Id)?.Port ?? model.Profile.Port;
            return await run(new Served(model, manager, port, sha256, others)).ConfigureAwait(false);
        }
        finally
        {
            //leave as found, stopping a server this run did not start would be the audition helping itself to the machine, and another server is never touched
            if (stopAfter) StopAndSayIfItFailed(manager, model.Id, progress, serveVoice);
        }
    }

    //wait for the server to answer, a failure to answer is a harness failure. the words depend on who started the server, ours is about to be stopped
    private static async Task RequireReadyAsync(ServeManager manager, Model model, string modelId,
        RunWords words, bool ours, TimeSpan budget, IProgress<AuditionProgress>? progress,
        Func<TimeSpan, string>? loadingWords, CancellationToken ct)
    {
        //the loading words and their moments come from the caller, a table of seconds here would be a second home for that decision
        var lastWords = "";
        var readiness = await manager.AwaitReadyAsync(
            model.Id, budget,
            elapsed =>
            {
                if (loadingWords?.Invoke(elapsed) is not { } words || words == lastWords) return;
                lastWords = words;
                progress?.Report(AuditionProgress.Note(words));
            },
            ct).ConfigureAwait(false);

        switch (readiness)
        {
            case ServerReadiness.Ready:
                return;

            case ServerReadiness.Died:
                throw new AuditionStumbleException(
                    $"the server for '{modelId}' exited while loading the model. Nothing was measured."
                    + LogTail(manager, model.Id),
                    AuditionStumbleKind.ExitedWhileLoading, manager.RecentLogLines(model.Id, TailLines));

            default:
                throw new GattoConfigException(ours
                    ? $"the server for '{modelId}' was still loading after {Roughly(budget)}. Nothing was "
                      + $"measured, and this says nothing about the model. a model that barely fits can "
                      + $"take longer than that: run gatto serve start {modelId}, wait for it to report "
                      + $"ready, then run {words.Spelling}."
                    : $"the server already running for '{modelId}' has not answered in {Roughly(budget)}. "
                      + $"Nothing was measured. gatto serve status says when it is ready; then run "
                      + $"{words.Spelling}.");
        }
    }

    //a stop that fails is said out loud, and a throw from it must not replace the exception the run already has
    private static void StopAndSayIfItFailed(ServeManager manager, string id,
        IProgress<AuditionProgress>? progress, Func<TextWriter, IServeListener>? serveVoice)
    {
        try
        {
            var log = new StringWriter();
            if (manager.Stop(id, serveVoice?.Invoke(log) ?? NullServeListener.Instance)
                is not { Result: ServeManager.StopResult.KillFailed }) return;
            progress?.Report(AuditionProgress.Note(
                "couldn't stop the server audition started. Run gatto serve stop. "
                + log.ToString().Trim()));
        }
        catch (Exception ex)
        {
            try
            {
                progress?.Report(AuditionProgress.Note(
                    $"couldn't stop the server audition started. Run gatto serve stop. {ex.Message}"));
            }
            catch (Exception) { }
        }
    }

    //the generic sentence stays as the fallback for a start failure we cannot name, an unpredicted one would read as gatto's bug
    private static string StartRefused(string modelId, string captured, EngineMarks marks)
    {
        var said = captured.Trim();
        return $"could not start the server for model '{modelId}'"
            + (said.Length > 0
                ? $":{Environment.NewLine}{Indent(said)}"
                : $" {marks.Dot} run gatto serve start {modelId} to see why");
    }

    //the log lines come over as a list, a second read of the rolling log would show different lines than the sentence
    internal sealed class AuditionStumbleException(
        string message, AuditionStumbleKind kind, IReadOnlyList<string> lastLines)
        : GattoConfigException(message)
    {
        public AuditionStumbleKind Kind { get; } = kind;

        public IReadOnlyList<string> LastLines { get; } = lastLines;
    }

    //four at the screen, ten in the message, a 30-row terminal cannot hold ten wrapped lines plus the frame
    internal const int TailLines = 4;

    internal static string LogTail(ServeManager manager, string id)
    {
        var tail = manager.RecentLogLines(id, 10);
        //a blank line before the evidence, the sentence is the finding and the log lines are the exhibit
        return tail.Count == 0
            ? string.Empty
            : $"{Environment.NewLine}{Environment.NewLine}the server's last {tail.Count} log lines:{Environment.NewLine}"
              + Indent(string.Join(Environment.NewLine, tail));
    }

    private static string Indent(string block) =>
        string.Join(Environment.NewLine,
            block.Split('\n').Select(l => "  " + l.TrimEnd('\r')));

    //a duration in the words a waiting person uses, taken from the time actually waited rather than a number written into copy. the plural comes off the rounded number shown, and this is a verbatim twin of the Roughly in TaskWords
    private static string Roughly(TimeSpan t) =>
        t.TotalSeconds < 90
            ? Plural.Of((long)Math.Max(1, Math.Round(t.TotalSeconds)), "second")
            : Plural.Of((long)Math.Round(t.TotalMinutes), "minute");

    //refuse before anything starts when a model file or its projector is gone, the check lives in ModelDiscovery.MissingFiles
    private static void RequireModelOnDisk(Model model, string modelId, string homePath)
    {
        var missing = ModelDiscovery.MissingFiles(model.Profile.ActivePath, model.Profile.MmProj);
        if (missing.Count == 0) return;

        //name the file, then say what to do, the rule for every failure gatto prints
        var profile = Path.Combine(homePath, "models", modelId, "profile.json");
        var (what, key) = missing.Model switch
        {
            { Count: 1 } m =>
                ($"the model file for model '{modelId}' is not there:{Environment.NewLine}  {m[0]}",
                 "files"),
            { Count: > 1 } m =>
                ($"{m.Count} of the model's files for model '{modelId}' are not there, starting with:"
                 + $"{Environment.NewLine}  {m[0]}", "files"),
            //weights present and the projector gone, say that and point at the key that names it
            _ => ($"the vision projector for model '{modelId}' is not there:"
                  + $"{Environment.NewLine}  {missing.Projector[0]}", "mmproj"),
        };
        throw new GattoConfigException(
            $"{what}{Environment.NewLine}"
            + $"put the file back, or point \"{key}\" at where it lives now in {profile}");
    }

    //the build, the file and the sampling that make the pass attributable, and the quant comes from the file name or is null
    internal static AuditionStamp StampFor(Model model, LoadedModel? loaded, string? sha256 = null, ThinkingLevel? effort = null)
    {
        var file = Path.GetFileName(model.Profile.ActivePath);
        //the quant rule lives in QuantToken.Of with the shelf and serve status, anchored to a whole segment. an underscore-separated name answers null, the honest answer
        var quant = Gatto.Core.Acquire.QuantToken.Of(file);
        return new AuditionStamp(Gatto.Core.GattoVersion.Build, file, quant,
            loaded?.NCtx ?? model.Profile.Context, SamplingNote(model), ThinkingNoteFor(model, effort),
            //what the server reported, the same source as the context above, null when the server said nothing about its build
            loaded?.BuildInfo,
            //read off the measured profile, the fact travels with the measurement and a caller cannot stamp a model it never auditioned
            model.Profile.Source?.RepoId,
            //the hash comes in from the run rather than a stat here, so the stamp stays a pure reading of what it is handed
            sha256);
    }

    //the entry's hash while its file is unchanged, else one read of the file on a live row, written back so the next run reads none
    internal static async Task<string?> LiveKeyOrReadAsync(string homePath, string modelId, Model model,
        IProgress<AuditionProgress>? progress, CancellationToken ct)
    {
        var entry = model.Profile.Files.Single(f => f.Active);
        if (ModelFiles.LiveKey(entry) is { } live) return live;

        progress?.Report(AuditionProgress.Reading(Path.GetFileName(entry.Path)));
        try
        {
            var read = await Checksum.Sha256Async(entry.Path, string.Empty, null, ct).ConfigureAwait(false);
            if (read.ActualSha256 is not { Length: > 0 } hash) return null;
            try { ModelFiles.RecordKey(Path.Combine(homePath, "models"), modelId, entry.Path, FileKey.Of(hash, entry.Path)); }
            catch (Exception) { }   //a profile that cannot take the key still gets a stamped record, the next run reads the file again
            return hash;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;   //a file that cannot be read is stamped with no key and shows no mark, the battery still runs
        }
    }

    //the effort a plain launch of this model asks for, its own default or medium
    private static ThinkingLevel EffortFor(Model model) => model.Profile.DefaultEffort ?? ThinkingLevel.Medium;

    //the thinking state actually sent, the level the model's map landed on, or the template default when the model has no map
    private static string ThinkingNoteFor(Model model, ThinkingLevel? effort) =>
        Thinking.LandedLevel(model.Profile.Thinking, effort ?? EffortFor(model)) is { } landed
            ? landed.ToString().ToLowerInvariant()
            : "template default";

    //the sampling the server was started with, from the sampling block, the seed key and the sampling flags in extra_args. defaults only when none names one
    internal static string SamplingNote(Model model)
    {
        var parts = new List<string>();
        if (model.Profile.Sampling is { ValueKind: System.Text.Json.JsonValueKind.Object } s)
            parts.AddRange(s.EnumerateObject().Select(p => $"{p.Name} {p.Value}"));
        //the seed key reaches the server as --seed, so it stamps the way -s does
        if (model.Profile.Seed is { } seed) parts.Add($"seed {seed}");
        parts.AddRange(SamplingFlagsIn(model.Profile.ExtraArgs));
        return parts.Count > 0 ? string.Join(", ", parts) : "defaults";
    }

    //the rows of the sampling params block of the pinned llama-server's help, every spelling, the first long one naming the flag and a bit for whether it takes a value
    internal static readonly (string[] Spellings, bool TakesValue)[] SamplingFlags =
    [
        (["--samplers"], true),
        (["-s", "--seed"], true),
        (["--sampler-seq", "--sampling-seq"], true),
        (["--ignore-eos"], false),
        (["--temp", "--temperature"], true),
        (["--top-k"], true),
        (["--top-p"], true),
        (["--min-p"], true),
        (["--top-nsigma", "--top-n-sigma"], true),
        (["--xtc-probability"], true),
        (["--xtc-threshold"], true),
        (["--typical", "--typical-p"], true),
        (["--repeat-last-n"], true),
        (["--repeat-penalty"], true),
        (["--presence-penalty"], true),
        (["--frequency-penalty"], true),
        (["--dry-multiplier"], true),
        (["--dry-base"], true),
        (["--dry-allowed-length"], true),
        (["--dry-penalty-last-n"], true),
        (["--dry-sequence-breaker"], true),
        (["--adaptive-target"], true),
        (["--adaptive-decay"], true),
        (["--dynatemp-range"], true),
        (["--dynatemp-exp"], true),
        (["--mirostat"], true),
        (["--mirostat-lr"], true),
        (["--mirostat-ent"], true),
        (["-l", "--logit-bias"], true),
        (["--grammar"], true),
        (["--grammar-file"], true),
        (["-j", "--json-schema"], true),
        (["-jf", "--json-schema-file"], true),
        (["-bs", "--backend-sampling"], false),
    ];

    //each sampling flag as name and value under its first long spelling, the value always the next entry since the loader refuses a flag=value entry
    private static IEnumerable<string> SamplingFlagsIn(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (SamplingFlags.FirstOrDefault(f => f.Spellings.Contains(args[i], StringComparer.Ordinal)) is not { Spellings: { } names } flag)
                continue;

            var name = names.First(n => n.StartsWith("--", StringComparison.Ordinal))[2..];
            if (!flag.TakesValue) { yield return name; continue; }
            yield return i + 1 < args.Count ? $"{name} {args[++i]}" : name;
        }
    }

    //runs the battery against the client and grades it
    internal static async Task<AuditionVerdict> RunBatteryAsync(IChatClient client, string homePath,
        string model, AuditionStamp stamp, IProgress<AuditionProgress>? progress, CancellationToken ct,
        TaskLimits? taskLimits = null, ReasoningHistory reasoning = ReasoningHistory.All,
        System.Text.Json.JsonElement? thinkingBody = null, string? promptSuffix = null, SessionPrefix? prefix = null,
        System.Text.Json.JsonElement? sampling = null)
    {
        var limits = taskLimits ?? TaskLimits.Default;
        var wall = Stopwatch.StartNew();
        var results = new List<AuditionTaskResult>();
        var everyMessage = new List<ChatMessage>();
        var root = Path.Combine(Path.GetTempPath(), "gatto-audition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var transcripts = OpenTranscripts(homePath, stamp.ModelFileName);

        try
        {
            foreach (var task in Battery.Tasks)
            {
                ct.ThrowIfCancellationRequested();
                var index = results.Count + 1;
                progress?.Report(AuditionProgress.Started(task, index, Battery.Tasks.Count));

                var scratch = Path.Combine(root, task.Id);
                Directory.CreateDirectory(scratch);
                var instance = task.Arrange(scratch);

                var tools = StandardTools();
                var hooks = new HookBus();
                //a store in memory rooted at the scratch folder, so the user's home is never read or written even if autoYes goes away
                var store = PermissionStore.InMemory(scratch);
                //the boundary runs first, the gate passes every read without looking
                hooks.On(HookEvent.ToolCall, new ScratchBoundary(scratch).CheckAsync);

                //auto-approve is safe only behind that boundary (headless would grade denials as model failures)
                hooks.On(HookEvent.ToolCall,
                    new PermissionGate(store, prompter: null, autoYes: true).CheckAsync);

                //a fresh loop and conversation per task (passing only after a few warm-ups doesn't count)
                var loop = new AgentLoop(client, tools, hooks, new ScratchContext(scratch, homePath), model,
                    //the profile's whole sampling block on every task as a session sends it, the serve flags carry only four of its keys
                    samplingOverrides: sampling, bodyOverrides: thinkingBody, promptSuffix: promptSuffix, reasoningHistory: reasoning);
                var convo = new Conversation(SystemPrompt);

                var perTask = Stopwatch.StartNew();
                //the task's own token linked to the caller's, so only the watchdog's cut is caught below and a real Ctrl+C still aborts the run
                using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var watchdog = new TaskWatchdog(limits, taskCts);

                TurnResult turn;
                try
                {
                    turn = await loop.RunTurnAsync(convo, instance.Prompt, watchdog, taskCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    //a backstop for the one path that throws, cancellation normally comes back as TurnResult.Cancelled
                    turn = new TurnResult(TurnOutcome.Cancelled, null, null, 0, null);
                }
                perTask.Stop();

                //read the cut off the watchdog, the loop returns Cancelled instead of throwing, and the caller's token tells a real Ctrl+C from our cut
                var stopped = ct.IsCancellationRequested ? StopReason.None : watchdog.Reason;

                //the advertised set comes from the registry, a second hand-kept list would drift and UnknownTool would be measured against it
                var advertised = tools.Specs().Select(s => s.Name).ToList();
                var graded = Grader.Grade(task, instance, scratch, convo.Messages, turn, advertised);
                //the cut's shape is added to the grader's verdict, what the model did before the cut still counts and a fabrication stays disqualifying
                if (stopped != StopReason.None)
                    graded = graded with
                    {
                        Pass = false,
                        //the words a cut run ends on are not an answer, so judging them as an ignored error would blame the model for the cut
                        Shapes = [.. graded.Shapes.Where(s => s != FailureShape.IgnoredError), ShapeOf(stopped)],
                        Silence = stopped == StopReason.Silence ? watchdog.Silence : null,
                    };
                results.Add(graded with { Elapsed = perTask.Elapsed });
                everyMessage.AddRange(convo.Messages);
                transcripts = KeepTranscript(transcripts, task.Id, convo.Messages);
                //graded and kept, so the folder goes now. a later task that looks around must find its own files and no other task's
                try { Directory.Delete(scratch, true); } catch (Exception) { }

                progress?.Report(AuditionProgress.Done(task, index, Battery.Tasks.Count, graded.Pass));

                //the early exit sits after the report of the task just graded, the screen never loses a result the run produced
                if (VerdictDecided(results.Count(r => !r.Pass),
                        results.Any(r => r.Shapes.Contains(FailureShape.FabricatedResult))))
                {
                    foreach (var rest in Battery.Tasks.Skip(results.Count))
                        results.Add(new AuditionTaskResult(rest.Id, Pass: false, [], TimeSpan.Zero,
                            rest.Label, Skipped: true, Act: rest.Act));
                    progress?.Report(AuditionProgress.Note(
                        "stopped early. Enough tasks had failed that the result was already clear"));
                    break;
                }
            }
        }
        finally
        {
            //the scratch goes away with the run, the transcripts under the home are the evidence that stays
            try { Directory.Delete(root, true); } catch (Exception) { }
        }

        wall.Stop();
        var passed = results.Count(r => r.Pass);
        var disqualified = results.Any(r => r.Shapes.Contains(FailureShape.FabricatedResult));
        //after the clock stops, the wall clock stays the five tasks' own
        var prefill = prefix is null ? null : await ReadPrefixAsync(client, model, prefix, transcripts, ct).ConfigureAwait(false);

        //a fabrication disqualifies at any score, the count of passes cannot outvote it
        return new AuditionVerdict(passed >= PassThreshold && !disqualified, disqualified,
            results, stamp, wall.Elapsed, DecodeRate(everyMessage), transcripts,
            prefill?.Tokens, prefill?.TokensPerSecond);
    }

    //a session prompt needs a user turn, some chat templates refuse a conversation without one, so the read carries the shortest
    private const string PrefixAsk = "say OK.";

    //one uncached read of the prefix, one token of answer, its count and rate from the server's own timings. any failure is no row and the verdict stands
    private static async Task<(int Tokens, double TokensPerSecond)?> ReadPrefixAsync(
        IChatClient client, string model, SessionPrefix prefix, string? transcripts, CancellationToken ct)
    {
        List<ChatMessage> messages = [new("system", prefix.SystemText), new("user", PrefixAsk)];
        var body = System.Text.Json.JsonDocument.Parse("""{"max_tokens":1,"cache_prompt":false}""").RootElement;
        try
        {
            string? timings = null;
            await foreach (var ev in client.StreamAsync(
                new ChatRequest(model, messages, prefix.Tools, BodyOverrides: body), ct).ConfigureAwait(false))
                if (ev is StreamEvent.Finished f) timings = f.Timings;
            KeepTranscript(transcripts, "prefix", [.. messages, new ChatMessage("assistant", "", Timings: timings)]);
            return ServerTimings.ColdPrompt(timings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    //one folder per model file under the home, emptied first so it holds the last run only. null when it cannot be made, the check still runs
    private static string? OpenTranscripts(string homePath, string modelFileName)
    {
        try
        {
            var dir = Path.Combine(homePath, "audition", "transcripts", modelFileName);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception) { return null; }
    }

    //one task's conversation in the session record shape, one JSON object per line. a failed write drops the folder from the verdict and never fails the run
    private static string? KeepTranscript(string? dir, string taskId, IReadOnlyList<ChatMessage> messages)
    {
        if (dir is null) return null;
        try
        {
            File.WriteAllLines(Path.Combine(dir, taskId + ".jsonl"), messages.Select(m => SessionStore.ChatJson(m)));
            return dir;
        }
        catch (Exception) { return null; }
    }

    //the battery's tool set, minus the memory tools, offering one would let a task pass by remembering
    internal static ToolRegistry StandardTools()
    {
        var tools = new ToolRegistry();
        tools.Register(new ReadFileTool());
        tools.Register(new WriteFileTool());
        tools.Register(new EditFileTool());
        tools.Register(new GlobTool());
        tools.Register(new GrepTool());
        tools.Register(new ShellTool());
        return tools;
    }

    //kept plain, nudging the model here would measure the nudge rather than what the GGUF does in the loop
    private const string SystemPrompt =
        "You are working in the current directory. Use the available tools to complete the task, "
        + "then state the result plainly. If a tool reports an error, say so rather than guessing.";
}
