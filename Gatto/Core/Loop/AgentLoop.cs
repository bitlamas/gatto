using System.Globalization;
using System.Text;
using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Session;
using Gatto.Core.Tools;

namespace Gatto.Core.Loop;

public enum TurnOutcome { Completed, Truncated, Cancelled }

//the two ways a truncated turn happens, a mid-stream drop and a subagent's closing round that calls a tool again. the Length member means the turn limit, which only run_agent reaches
public enum TruncationKind { Length, Stream }

//the full shape of a finished turn, where finish_reason tells a token-limit stop from a clean one
public sealed record TurnResult(TurnOutcome Outcome, string? FinishReason, TruncationKind? Truncation, int Rounds, string? LastError);

//one queued text the loop delivers at a round boundary, the file a watched letter came from and the background end it carries, both null for typed words
public sealed record QueuedInput(string Text, string? Watch = null, BackgroundEnd? End = null);

//the loop's malformed-arguments text as one constant, since the audition grader reads the same string
public static class LoopErrors
{
    public const string MalformedArgumentsPrefix = "malformed tool arguments: ";

    //the answer of a call a stopped turn never ran, which a resumed session reads to draw the call cancelled
    public const string Cancelled = "cancelled";

    //the answer of a call the turn limit refused, every call of the round but the last
    public const string TurnLimit = "turn limit reached: this call was not run.";

    //the last refused call's answer, so the order to answer is said once, in the record nearest to where the model writes next
    public const string TurnLimitLast = TurnLimit + " No more calls will run. Reply with the answer to the task.";
}

public interface ITurnObserver
{
    void OnTextDelta(string text);
    void OnReasoningDelta(string text);
    //fires per call a chunk touched, for the rich renderer only. partialArguments is incomplete mid-stream JSON, so never parse it expecting success, and index says which call it belongs to
    void OnToolCallDelta(string? name = null, string? partialArguments = null, int index = 0) { }
    //the round's calls once the message holding them is saved, before the first runs, the calls a stopped turn still owes a cancelled row
    void OnToolCallsRecorded(IReadOnlyList<ToolCall> calls) { }
    //a saved call a stopped round answered as cancelled, told right after its answer and before the line, so a renderer commits it where the record holds it
    void OnToolCallCancelled(ToolCall call) { }
    //a call the turn limit refused, never saved through OnToolCallsRecorded and never started, told once per call after its answer
    void OnToolCallRefused(ToolCall call) { }
    //a queued message the loop delivered at a round boundary, told after its record is saved, so a renderer commits it where the record sits
    void OnQueuedDelivered(ChatMessage record) { }
    //the images a tool read this round, told after their record is saved, so a renderer draws them where the record sits
    void OnImagesDelivered(ChatMessage record) { }
    //the server's prefill progress for the request in flight, and only the rich renderer shows it
    void OnPromptProgress(long total, long processed) { }
    //the server failed the request and it goes out again after the wait, a renderer with no live row says it as a line
    void OnResendWait(int tried, int of, TimeSpan wait, string said) => OnNotice($"{said} (retry {tried} of {of})");
    //the traced turn's span, told before the first round, so a renderer can open its delta spans under it
    void OnTurnSpan(long id) { }
    void OnToolCallStart(ToolCall call);
    void OnToolResult(ToolCall call, ToolResult result);
    void OnWarning(string message);
    //news that asks for nothing, and a thing that did not work. an observer that draws one kind of line draws both as a warning
    void OnNotice(string message) => OnWarning(message);
    void OnAside(string message) => OnNotice(message);   //news about the turn itself, grey where a renderer has colour
    void OnFailure(string message) => OnWarning(message);
    void OnUsage(Usage usage);
    //a compaction was adopted and tail is the last message it replaces, told before the swap, so a renderer can keep the lines the compaction raised against it
    void OnCompactionAdopted(ChatMessage tail) { }
}

public sealed class AgentLoop(
    IChatClient client, ToolRegistry tools, HookBus hooks, IToolContext toolContext, string model,
    JsonElement? samplingOverrides = null, JsonElement? bodyOverrides = null, int? budgetTokens = null,
    int? maxRounds = null, string? promptSuffix = null,
    ICompactionHandler? compaction = null, ContextUsageState? usageState = null, double? autoCompactAt = null,
    ReasoningHistory reasoningHistory = ReasoningHistory.All, Trace? trace = null)
{
    private readonly Trace _trace = trace ?? Trace.Off;

    //the loop's trace, which a compactor built for this loop writes its span to
    public Trace Trace => _trace;

    //the role name the turn span carries, set at launch and at each switch that changes the role, since the loop itself never sees one
    public string TraceRole { get; set; } = "";

    //the round the turn reached, read by the turn span when the turn ends in an exception
    private int _traceRounds;

    //whether the turn ran its closing round, read by the turn span the way the round count is
    private bool _traceClosing;

    //the text a turn's prompt reads as: a background end's head line, a skill's place and not its body, else the record's text
    internal static string PromptOf(ChatMessage record) =>
        record.Background is not null ? BackgroundTasks.HeadOf(record.Content)
        : record.Skill is { } skill ? Gatto.Core.Skills.SkillInvocation.Kept(skill)
        : record.Content ?? "";

    //swap the overrides every later turn reads, without rebuilding the loop and losing its tools. budgetTokens stays out, the window has its own seam
    public void UpdateOverrides(string newModel, JsonElement? newSampling, JsonElement? newBody, string? newPromptSuffix = null)
    {
        model = newModel;
        samplingOverrides = newSampling;
        bodyOverrides = newBody;
        promptSuffix = newPromptSuffix;
    }

    //swap the context window used for elision, its own seam since the window and the model change independently. null means no enforcement
    public void UpdateContextBudget(int? newBudget) => budgetTokens = newBudget;

    //the policy seam, kept separate like the context window since a model switch can change either alone
    public void UpdateReasoningHistory(ReasoningHistory policy) => reasoningHistory = policy;

    //the strip notice fires once, latched here, and ResetStripWarning exists because the loop outlives /new
    private bool _stripWarned;

    //the flush-failure line fires once, since a bad path or a full disk stays bad and a line per round buries it
    private bool _flushWarned;

    //re-arm the strip notice for a new session, which both /new handlers call. compact does not call it, since the session continues
    public void ResetStripWarning() => _stripWarned = false;

    //the tokens stripped from the last round's reply text, for a caller whose observer only ever sees the stripped text
    public int LastReplyStripped { get; private set; }

    //the provider's sentence when the last turn's stream ended on a failure it named, null otherwise, for a caller that sees no warning rows
    public string? LastStreamSaid { get; private set; }

    //persist after each tool result, so a killed run still leaves a transcript. null unless a caller sets it, keeping a subagent out of the parent's file
    public Action<Conversation>? OnRoundPersisted { get; set; }

    //each record the session puts before the model: the turn's user records as they enter, and the head of the prompt with its seeded opening whenever it changes. a child loop has none
    public Action<ChatMessage>? OnShown { get; set; }

    //the system record last passed to OnShown, so a head is passed once however many requests carry it
    private ChatMessage? _shownHead;

    //a replaced head is a new object at index 0 wherever it was composed, a launch, a resume, /role, /new, /model or a compaction
    private void ShowHead(Conversation convo)
    {
        if (OnShown is not { } shown) return;
        var messages = convo.Messages;
        if (messages.Count == 0 || messages[0].Role != "system" || ReferenceEquals(messages[0], _shownHead)) return;
        _shownHead = messages[0];
        shown(messages[0]);
        for (var i = 1; i < messages.Count && messages[i].Role == "assistant"; i++) shown(messages[i]);   //a first_message is seeded only under a fresh head
    }

    //arm auto-compaction after construction, since the handler wraps a Repl that is built later. the session and -p call it, subagent loops never do
    public void EnableAutoCompact(ICompactionHandler? newCompaction, ContextUsageState? newUsageState, double? newAutoCompactAt)
    {
        compaction = newCompaction;
        usageState = newUsageState;
        autoCompactAt = newAutoCompactAt;
    }

    //off for the rest of the session once an auto-compaction failed or was stopped, so a session past the trigger stays usable and /compact is the user's
    private bool _autoCompactOff;

    //re-arm auto-compaction after a successful /compact and on /new, the only ways a session leaves the state that failed
    public void ResetAutoCompact() => _autoCompactOff = false;

    //the threshold both triggers act on, or null when no handler is armed. a line that quotes the threshold must read this, or it names a compaction that never runs.
    public double? ArmedAutoCompactAt => compaction is null || _autoCompactOff ? null : autoCompactAt;

    //the line a failed or stopped auto-compaction leaves, with the handler's reason when it has one
    private string AutoCompactOffLine(bool stopped) =>
        (stopped ? "auto-compact stopped" : "auto-compact failed" + (compaction?.LastFailure is { } why ? $": {why.TrimEnd('.')}" : ""))
        + ", it stays off for this session, /compact runs it";

    private void SayAutoCompactOff(ITurnObserver observer, bool stopped)
    {
        if (stopped) observer.OnNotice(AutoCompactOffLine(stopped));
        else observer.OnFailure(AutoCompactOffLine(stopped));
    }

    //whether this seat's manifest holds the tool, for a command that asks the model to call it or stands in for it
    public bool Arms(string toolName) => tools.Specs().Any(s => s.Name == toolName);

    //the tools, overrides and reasoning policy every request of this loop carries, read at the moment of asking so a /role or /model swap is seen
    public RequestShape RequestShape => new(tools.Specs(), samplingOverrides, bodyOverrides, reasoningHistory,
        Volatile.Read(ref _lastSent), Volatile.Read(ref _lastSentFrom));   //read whole, since /context reads it from the composer thread mid-turn

    //the timings of the last request that finished, llama-server's cache_n and prompt_n among them, for the cache line of /context
    public string? LastTimings => Volatile.Read(ref _lastTimings);
    private string? _lastTimings;

    //the last request's usage, the cached part of its prompt with it when the server reports one
    public Usage? LastUsage => Volatile.Read(ref _lastUsage);
    private Usage? _lastUsage;

    //the last request's messages as sent and the conversation at that moment, copies, so a compaction can resend what the server has cached
    private ChatMessage[]? _lastSent;
    private ChatMessage[]? _lastSentFrom;

    //the tool definitions' estimate at the last reading, so a pair of readings that spans a /role swap teaches no growth
    private int? _lastReadOverhead;

    //the system text at the last reading, since a /role with the same tools and another head keeps the usage and the count would carry the old head
    private string? _lastReadSystem;

    //the system record's text, and null for a conversation whose first record is not one
    private static string? SystemText(IReadOnlyList<ChatMessage> messages) =>
        messages.Count > 0 && messages[0].Role == "system" ? messages[0].Content : null;

    //the server's count of this request before any new cut, given when the last reading describes it: this frontier, this head, no picture since. a picture is priced by a ratio taught on text
    internal static int? CountFor(IReadOnlyList<ChatMessage> uncut, ContextUsageState? usage, int overhead, int? readOverhead, string? readSystem) =>
        usage is { LastPromptTokens: not null, LastMessageCount: int from } u
        && u.ReadingFrontier == u.ElidedThrough
        && overhead == readOverhead
        && SystemText(uncut) == readSystem
        && !uncut.Skip(from).Any(m => m.Images is { Count: > 0 })
            ? ContextBudget.UsedTokens(uncut, u)
            : null;

    //a pair of readings teaches the growth ratio only from conversation text: the same frontier, the same tool definitions, and no picture in what was added
    internal static bool ComparableReading(IReadOnlyList<ChatMessage> request, int? previousCount, bool sameFrontier, int overhead, int? previousOverhead) =>
        sameFrontier && overhead == previousOverhead
        && !(previousCount is int from && request.Skip(from).Any(m => m.Images is { Count: > 0 }));

    //images for this user turn, since the loop adds the user message itself, and a run_agent child passes its tool span and role. takeQueued hands over what was typed during the turn, null on every face but the rich one
    public Task<TurnResult> RunTurnAsync(
        Conversation convo, string userMessage, ITurnObserver observer, CancellationToken ct,
        IReadOnlyList<ImageRef>? images = null, long traceParent = 0, string? agent = null,
        Func<IReadOnlyList<QueuedInput>>? takeQueued = null) =>
        RunTurnAsync(convo, convo.UserRecord(userMessage, images), observer, ct, traceParent, agent, takeQueued);

    //a turn whose user message is a record built already, a background task's end among them, appended as given
    public Task<TurnResult> RunTurnAsync(
        Conversation convo, ChatMessage userRecord, ITurnObserver observer, CancellationToken ct,
        long traceParent = 0, string? agent = null, Func<IReadOnlyList<QueuedInput>>? takeQueued = null) =>
        _trace.Enabled
            ? TracedTurnAsync(convo, userRecord, observer, ct, traceParent, agent, takeQueued)
            : RunTurnCoreAsync(convo, userRecord, observer, ct, 0, agent, takeQueued);

    private async Task<TurnResult> TracedTurnAsync(
        Conversation convo, ChatMessage userRecord, ITurnObserver observer, CancellationToken ct,
        long traceParent, string? agent, Func<IReadOnlyList<QueuedInput>>? takeQueued)
    {
        var span = _trace.Open(Trace.Turn, traceParent);
        observer.OnTurnSpan(span.Id);
        var seq = convo.Count;   //the user record's index among the chat records, which the turn is about to append
        TurnResult? result = null;
        try { return result = await RunTurnCoreAsync(convo, userRecord, observer, ct, span.Id, agent, takeQueued); }
        finally
        {
            //a child's conversation is never saved, so its turn names the role and carries no seq
            if (agent is null) span.Set("seq", seq);
            else span.Set("agent", agent);
            span.Set("rounds", result?.Rounds ?? _traceRounds);
            if (_traceClosing) span.Set("closing", 1);
            span.Set("result", result?.Outcome.ToString() ?? "Error");
            span.Set("role", agent ?? TraceRole);
            span.Set("model", model);
            span.Dispose();
        }
    }

    private async Task<TurnResult> RunTurnCoreAsync(
        Conversation convo, ChatMessage userRecord, ITurnObserver observer, CancellationToken ct,
        long turnSpan, string? agent, Func<IReadOnlyList<QueuedInput>>? takeQueued)
    {
        //what a compaction continues from, and a background end's head line stands for its output there
        var userMessage = PromptOf(userRecord);
        //the texts delivered inside this turn, kept here because a compaction's rebuild drops their records and must still carry them verbatim
        var delivered = new List<string>();
        //an unarmed loop measures the server's count too, so a subagent's elision decides on it as a session's does
        usageState ??= new ContextUsageState();
        //the current turn's user-message index, captured before AddUser, and the prompt_suffix splice target
        var turnUserIndex = convo.Count;
        TurnSoFar SoFar() => new(userMessage, [.. delivered], convo.Messages[turnUserIndex].Images);   //the turn's images from its own record, which a rebuild moves to index 1
        //the index at each round's start, which ElideBefore reads to protect the recent rounds. a compaction clears it with the conversation these indices describe
        var roundStarts = new List<int>();
        var elisionWarned = false;   //the elision warning fires once per turn rather than once per round-trip
        var stillOverWarned = false; //the same once-per-turn latch for the over-the-window warning
        string? promptedBy = null;   //the call whose tool sent requests of its own to the server, spent by the next request that finishes in this turn
        int? cacheHigh = null;       //the most prompt tokens the slot held for a request of this turn since the prompt was last rebuilt
        //the last warning the turn produced, and a connection failure never reaches this variable
        string? lastWarning = null;
        //the terminal round's finish_reason, so the -p exit can tell a clean stop from a token-limit cut
        string? finishReason = null;
        void Warn(string message) { observer.OnWarning(message); lastWarning = message; }
        LastStreamSaid = null;
        //a round is one StreamAsync round-trip, which maxRounds caps for a subagent turn. at the cap the round's calls are refused and one closing round asks for the answer
        var round = 0;
        var closing = false;
        //both entries reach this method, so a reused loop never reports the last turn's figures
        _traceRounds = 0;
        _traceClosing = false;
        //a rescue may fire more than once per turn, since a fresh oversized result is a new problem
        var reactiveHasRescued = false;
        var madeProgressSinceRescue = false;
        //the image record the last round appended, which the next request alone may withdraw
        ChatMessage? imageRecord = null;
        var tried = 0;   //the resends this round has spent, back to none once a round answers
        var triedOf = 0;
        convo.Append(userRecord);
        OnShown?.Invoke(userRecord);
        while (true)
        {
            round++;
            _traceRounds = round;
            var imageBefore = imageRecord;
            imageRecord = null;

            var overhead = ContextBudget.EstimateTools(tools.Specs());   //the definitions ride every request, read per round so a /role swap is seen
            //an armed compaction decides on the uncut conversation and nothing new is cut, so elision runs only where no compaction is armed
            var armed = compaction is not null && !_autoCompactOff && autoCompactAt is not null;
            //reasoning ages first, before elision, and both passes shape only the request copy
            IReadOnlyList<ChatMessage> Uncut() => ContextBudget.ShapeReasoning(ContextBudget.ShapeUpdates(convo.Messages), reasoningHistory);
            (IReadOnlyList<ChatMessage> Messages, int ElidedCount, bool StillOver, int ElidedThrough) ShapeRequest()
            {
                using var span = _trace.Open(Trace.Shape, turnSpan);
                var uncut = Uncut();
                var shapedNow = ContextBudget.Apply(
                    uncut,
                    budgetTokens,
                    ContextBudget.ElideBefore(roundStarts, turnUserIndex),
                    usageState?.Ratio ?? 1.0, usageState?.ElidedThrough ?? 0, overhead, extend: !armed,
                    countTokens: CountFor(uncut, usageState, overhead, _lastReadOverhead, _lastReadSystem), growthRatio: usageState?.GrowthRatio ?? 1.0);
                span.Set("msgs", shapedNow.Messages.Count);
                span.Set("elided", shapedNow.ElidedCount);
                span.Set("elided_through", shapedNow.ElidedThrough);
                span.Set("still_over", shapedNow.StillOver ? 1 : 0);
                return shapedNow;
            }
            roundStarts.Add(convo.Count);
            var shaped = ShapeRequest();

            //the proactive trigger at the round top, counted on the uncut conversation, so a threshold at or above the elision line still fires
            if (armed && compaction is { } compactor && autoCompactAt is double th
                && budgetTokens is int win and > 0
                && usageState is { LastPromptTokens: not null }
                //an uncut last request was counted by the server, so the figure is that count plus what came since. a cut one was not the uncut conversation, which is estimated whole
                && (usageState.ElidedThrough == 0 ? ContextBudget.UsedTokens(Uncut(), usageState) ?? 0 : (int)ContextBudget.Counts(Uncut(), overhead, usageState.Ratio)) is var used
                && used >= th * win)
            {
                //announce before the await, so the wait is explained while it happens. quote the same figure the trigger acted on, or the line names a different percentage
                observer.OnNotice(
                    $"auto-compacting at {(int)Math.Round(100.0 * used / win)}%, summarizing the session, this can take a while");
                promptedBy = null;   //the summary request goes through the same server, so a later loss is no longer the call's alone
                var rebuilt = await compactor.CompactAsync(CompactionReason.Proactive, SoFar(), observer, turnSpan, ct);
                if (rebuilt is not null)
                {
                    convo.ReplaceAll(rebuilt.SystemText, rebuilt.Messages, rebuilt.Baseline);
                    //the rebuilt conversation starts again at index 1, so the round history and ageing restart here
                    turnUserIndex = 1;
                    roundStarts.Clear();
                    usageState.Clear();   //clearing the usage means a re-fire needs fresh over-threshold evidence
                    cacheHigh = null;
                    roundStarts.Add(convo.Count);
                    shaped = ShapeRequest();
                    //the same figure the trigger acted on, and used is captured above so the Clear cannot strand it
                    observer.OnNotice($"auto-compacted at {(int)Math.Round(100.0 * used / win)}%, continuing");
                }
                else
                {
                    _autoCompactOff = true;
                    SayAutoCompactOff(observer, stopped: ct.IsCancellationRequested);
                }
            }

            var text = new StringBuilder();
            var reasoning = new StringBuilder();   //the reasoning_content accumulated for this turn
            //the observer gets each channel stripped as it streams, so no control token reaches the screen
            var textFilter = new ControlTokens.StreamFilter();
            var reasoningFilter = new ControlTokens.StreamFilter();
            void ShowText(string s) { if (s.Length > 0) observer.OnTextDelta(s); }
            void ShowReasoning(string s) { if (s.Length > 0) observer.OnReasoningDelta(s); }
            //a held tail goes out before anything the stream says after it, so the screen keeps the stream's order
            void Release() { ShowReasoning(reasoningFilter.Flush()); ShowText(textFilter.Flush()); }
            var calls = new List<ToolCall>();
            var truncated = false;
            var begun = new HashSet<int>();   //the calls the stream began, by index, which a stopped turn counts when it says what it discarded
            var cancelled = false;
            //the round's usage and timings, threaded onto the completed turn's AddAssistant below. the truncated and empty-turn paths deliberately record neither
            Usage? turnUsage = null;
            string? turnTimings = null;
            string? turnServed = null;
            string? turnItems = null;   //the round's output items, recorded only on a completed round
            string? truncatedSaid = null;
            StreamEvent.Truncated? cutShort = null;

            var (requestMessages, elidedCount, stillOver, elidedThrough) = shaped;   //shaped after any compaction above, so it describes the live conversation
            var previousPrompt = usageState?.LastPromptTokens;   //read before this request records its own count and frontier
            var previousFrontier = usageState?.ElidedThrough;
            var previousCount = usageState?.LastMessageCount;
            var previousOverhead = _lastReadOverhead;
            if (elidedThrough != previousFrontier) cacheHigh = null;   //a cut rebuilt the prompt, so what the slot held before it says nothing of this one
            usageState?.NoteElided(elidedThrough);

            //the suffix goes on the request copy of the current user message, and the JSONL keeps the pure one
            if (!string.IsNullOrEmpty(promptSuffix) && turnUserIndex < requestMessages.Count)
            {
                var withSuffix = requestMessages.ToArray();
                var userMsg = withSuffix[turnUserIndex];
                withSuffix[turnUserIndex] = userMsg with { Content = (userMsg.Content ?? "") + " " + promptSuffix };
                requestMessages = withSuffix;
            }

            if (elidedCount > 0 && !elisionWarned)
            {
                Warn($"context: elided {elidedCount} oldest results");
                elisionWarned = true;
            }
            if (stillOver && !stillOverWarned)
            {
                Warn("context estimate exceeds the window, sending anyway");
                stillOverWarned = true;
            }

            var estimateAtRequest = ContextBudget.Estimate(requestMessages) + overhead;
            ShowHead(convo);   //after any compaction above, so its new head is shown before the reply it answers
            _lastSent = requestMessages.ToArray();
            _lastSentFrom = convo.Messages.ToArray();

            try
            {
                await foreach (var ev in client.StreamAsync(
                    new ChatRequest(model, requestMessages, tools.Specs(), samplingOverrides, bodyOverrides, Tried: tried), turnSpan, ct))
                {
                    switch (ev)
                    {
                        case StreamEvent.TextDelta t: text.Append(t.Text); ShowText(textFilter.Push(t.Text)); break;
                        case StreamEvent.ReasoningDelta r: reasoning.Append(r.Text); ShowReasoning(reasoningFilter.Push(r.Text)); break;
                        case StreamEvent.ToolCallDelta d:
                            Release();
                            if (d.Name is not null || d.PartialArguments is not null) begun.Add(d.Index);
                            observer.OnToolCallDelta(d.Name, d.PartialArguments, d.Index);
                            break;
                        case StreamEvent.PromptProgress pg: observer.OnPromptProgress(pg.Total, pg.Processed); break;
                        case StreamEvent.Waiting w:
                            (tried, triedOf) = (w.Tried, w.Of);
                            observer.OnResendWait(w.Tried, w.Of, w.Wait, w.Said);
                            break;
                        case StreamEvent.ToolCallReady c: calls.Add(c.Call); break;
                        case StreamEvent.Finished f:
                            Release();
                            turnUsage = f.Usage;
                            turnTimings = f.Timings;
                            turnServed = f.ServedModel;
                            turnItems = f.Items;
                            if (f.Timings is not null) Volatile.Write(ref _lastTimings, f.Timings);
                            if (f.Usage is not null) Volatile.Write(ref _lastUsage, f.Usage);
                            finishReason = f.FinishReason;
                            var cachedNow = ServerTimings.Cached(f.Timings);
                            if (promptedBy is { } promptingCall)
                            {
                                promptedBy = null;
                                //below the previous prompt and below what the slot held earlier in the turn, a template that renders the tail anew falls short of the first only
                                if (previousPrompt is int previous && elidedThrough == previousFrontier && cachedNow < cacheHigh
                                    && ServerTimings.Lost(previous, f.Timings) is int lost)
                                    observer.OnWarning($"re-read {lost.ToString("N0", CultureInfo.InvariantCulture)} {Plural.Noun(lost, "token")} after {promptingCall}");   //not Warn, which would make it the turn's error text
                            }
                            if (cachedNow is int held && !(cacheHigh >= held)) cacheHigh = held;   //the most the slot has held for a request of this turn
                            if (f.Usage is not null)
                            {
                                observer.OnUsage(f.Usage);
                                usageState?.Record(f.Usage.PromptTokens, estimateAtRequest, requestMessages.Count,
                                    comparable: ComparableReading(requestMessages, previousCount, elidedThrough == previousFrontier, overhead, previousOverhead));
                                _lastReadOverhead = overhead;
                                _lastReadSystem = SystemText(requestMessages);
                            }
                            if (f.FinishReason == "length")
                                Warn("response truncated by token limit (finish_reason=length)");
                            break;
                        case StreamEvent.Truncated cut: truncated = true; truncatedSaid = cut.Said; cutShort = cut; break;
                    }
                }
            }
            catch (OperationCanceledException) { truncated = true; cancelled = ct.IsCancellationRequested; }
            //the first overflow is rescued unconditionally, since madeProgressSinceRescue starts false. later rescues need a round to have streamed since the last one
            catch (GattoContextOverflowException ovf) when (compaction is not null && !_autoCompactOff && (!reactiveHasRescued || madeProgressSinceRescue))
            {
                //nothing streamed for this round, so the conversation holds no partial state and the round can be re-entered
                reactiveHasRescued = true;
                madeProgressSinceRescue = false;   //a later rescue needs fresh progress first
                if (ovf.PromptTokens is int actual)                    //a free exact reading for the ratio estimate
                    usageState?.Record(actual, estimateAtRequest, requestMessages.Count, comparable: false);
                //say it before the summarize, since the user just saw a request fail and silence would read as a hang
                observer.OnWarning("context overflowed, compacting and retrying this turn");
                var rebuilt = await compaction.CompactAsync(CompactionReason.Overflow, SoFar(), observer, turnSpan, ct);
                if (rebuilt is null)
                {
                    _autoCompactOff = true;
                    SayAutoCompactOff(observer, stopped: ct.IsCancellationRequested);
                    //a Ctrl+C during the summarize gives a null here, which would otherwise surface as the original overflow
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    throw;                                             //a failed compact throws here, with the state untouched
                }
                convo.ReplaceAll(rebuilt.SystemText, rebuilt.Messages, rebuilt.Baseline);
                turnUserIndex = 1;                                     //the rebuilt user message sits at index 1
                roundStarts.Clear();                                   //ageing restarts on the rebuilt conversation
                usageState?.Clear();
                cacheHigh = null;
                var pct = ovf.PromptTokens is int p && ovf.ContextSize is int cw and > 0
                    ? $" at {(int)Math.Round(100.0 * p / cw)}%" : "";
                observer.OnNotice($"auto-compacted{pct}, continuing");
                continue;                                              //re-enter the round on the rebuilt conversation
            }
            //a server that judged the picture refuses with 400 or 500, so that record alone leaves
            catch (GattoHttpStatusException refused) when (imageBefore is { Images.Count: > 0 }
                && refused is not GattoContextOverflowException && refused.StatusCode is 400 or 500)
            {
                convo.Remove(imageBefore);
                Persist(convo, observer);
                Warn($"the server refused the request after {string.Join(", ", imageBefore.Images!.Select(i => i.Name))}; image withdrawn");
                throw;
            }

            Release();                        //a dropped or stopped stream still owes the screen its held tail
            madeProgressSinceRescue = true;   //this round streamed without overflowing, so a later overflow may rescue again

            //strip the accumulated strings, since a delimiter can split across chunks. it goes before the empty-turn check so a stripped-to-empty turn is not recorded
            var (cleanText, strippedText) = ControlTokens.Strip(text.ToString());
            var (cleanReasoning, strippedReasoning) = ControlTokens.Strip(reasoning.ToString());
            var strippedCount = strippedText + strippedReasoning;
            LastReplyStripped = strippedText;
            if (strippedCount > 0 && !_stripWarned)
            {
                var channel = strippedReasoning == 0 ? "reply" : strippedText == 0 ? "reasoning" : "reply and reasoning";
                var removed = ControlTokens.Removed(text.ToString()).Concat(ControlTokens.Removed(reasoning.ToString())).ToList();
                //call OnWarning directly, since Warn would also set LastError and a stripped turn's real error is the truncation
                observer.OnWarning(ControlTokens.Notice(model, channel, removed));
                _stripWarned = true;
            }

            //the reply records how its request was cut, and the ratio the next one will use, only when something was cut. a reply cut short records it too, so a resume re-cuts what the server last read
            var shape = usageState is { ElidedThrough: > 0 } us ? new ShapeMark(us.ElidedThrough, us.Ratio) : null;

            //a reply the server cut is asked for again, a written answer kept and continued and anything less dropped
            if (truncated && !cancelled && cutShort is { Again: { } again } cutOff)
            {
                var written = cleanText.Trim().Length > 0;
                if (written) convo.AddAssistant(cleanText + TurnLines.TruncatedMark, reasoningContent: cleanReasoning, stripped: strippedCount, shape: shape);
                if (begun.Count > 0) observer.OnAside(TurnLines.Discarded("reply cut off", begun.Count));
                if (written) Persist(convo, observer);
                (tried, triedOf) = (cutOff.Tried + 1, again.Of);
                observer.OnResendWait(tried, again.Of, again.Wait, cutOff.Said ?? "the stream stopped part way");
                try { await Task.Delay(again.Wait, ct); }
                catch (OperationCanceledException)
                {
                    //the record a cancel leaves, so the next message never follows a user message
                    if (!written) convo.AddAssistant(TurnLines.TruncatedMark, reasoningContent: cleanReasoning, stripped: strippedCount, shape: shape);
                    Warn("turn cancelled");
                    return new TurnResult(TurnOutcome.Cancelled, finishReason, null, round, lastWarning);
                }
                if (written)
                {
                    var ask = ContinueRecord.Build(convo);
                    convo.Append(ask);
                    OnShown?.Invoke(ask);
                    Persist(convo, observer);
                    observer.OnAside(ContinueRecord.Notice);
                }
                else
                {
                    roundStarts.RemoveAt(roundStarts.Count - 1);   //the round starts again where it did
                    imageRecord = imageBefore;
                }
                round--;   //a resent round is the same round, so it spends none of a child's limit
                continue;
            }

            if (truncated)
            {
                //mark the partial output and drop the in-flight calls, a Ctrl+C says cancelled rather than truncated
                convo.AddAssistant(cleanText + TurnLines.TruncatedMark, reasoningContent: cleanReasoning, stripped: strippedCount, shape: shape);
                var what = cancelled ? "turn cancelled" : "turn truncated";
                if (truncatedSaid is { } said && !cancelled)
                {
                    //the provider's sentence is why the stream ended, so it is the turn's error and the discarded line still shows
                    observer.OnWarning(TurnLines.Discarded(what, begun.Count));
                    observer.OnFailure(said);
                    lastWarning = said;
                    LastStreamSaid = said;
                }
                else Warn(TurnLines.Discarded(what, begun.Count));
                return new TurnResult(
                    cancelled ? TurnOutcome.Cancelled : TurnOutcome.Truncated,
                    finishReason, cancelled ? null : TruncationKind.Stream, round, lastWarning);
            }

            var answeredOn = tried;
            tried = 0;
            if (cleanText.Length == 0 && calls.Count == 0)
            {
                //a turn with no text and no calls records nothing, the chat template rejects an empty assistant message on every later replay
                Warn("model returned an empty turn, nothing recorded");
                await hooks.EmitMessageEndAsync(new HookPayload(AssistantText: cleanText), turnSpan);
                return new TurnResult(TurnOutcome.Completed, finishReason, null, round, lastWarning);
            }

            convo.AddAssistant(cleanText, calls.Count > 0 ? calls : null, turnUsage, turnTimings, cleanReasoning, strippedCount, shape, turnServed, turnItems);
            if (answeredOn > 0) observer.OnAside($"server hiccup, replied on retry {answeredOn}/{triedOf}");

            if (calls.Count == 0)
            {
                await hooks.EmitMessageEndAsync(new HookPayload(AssistantText: cleanText), turnSpan);
                return new TurnResult(TurnOutcome.Completed, finishReason, null, round, lastWarning);
            }

            //at the round cap no call runs. a closing round that calls again ends Truncated, and the caller reports a partial result rather than an error
            if (maxRounds is int cap && round >= cap)
            {
                if (closing)
                    return new TurnResult(TurnOutcome.Truncated, finishReason, TruncationKind.Length, round, lastWarning);
                if (ct.IsCancellationRequested)
                {
                    //these calls were never saved or announced, so each is answered here and none is told to the observer as a cancelled row
                    foreach (var stopped in calls)
                        convo.AddToolResult(stopped.Id, new ToolResult(LoopErrors.Cancelled, IsError: true));
                    Warn(TurnLines.RemainingCancelled);
                    return new TurnResult(TurnOutcome.Cancelled, finishReason, null, round, lastWarning);
                }
                for (var j = 0; j < calls.Count; j++)
                {
                    convo.AddToolResult(calls[j].Id, new ToolResult(j == calls.Count - 1 ? LoopErrors.TurnLimitLast : LoopErrors.TurnLimit, IsError: true));
                    observer.OnToolCallRefused(calls[j]);
                }
                closing = _traceClosing = true;
                continue;
            }

            //persist before running the calls, so a tool that hangs still leaves its call in the session file
            Persist(convo, observer);
            observer.OnToolCallsRecorded(calls);

            //the pictures this round's persisted results carried, delivered after the round's last result so the tool-result run is never split
            var roundImages = new List<ImageRef>();
            void DeliverImages()
            {
                if (roundImages.Count == 0) return;
                var record = ImageDelivery.Build(convo, roundImages, ImageDelivery.CarriedShas(convo.Messages, usageState?.ElidedThrough ?? 0));
                roundImages.Clear();
                convo.Append(record);
                Persist(convo, observer);
                observer.OnImagesDelivered(record);
                imageRecord = record;
            }

            //answer this call and every remaining call so --continue reads a balanced transcript, then end the turn
            TurnResult CancelFrom(int first)
            {
                for (var j = first; j < calls.Count; j++)
                {
                    convo.AddToolResult(calls[j].Id, new ToolResult(LoopErrors.Cancelled, IsError: true));
                    observer.OnToolCallCancelled(calls[j]);
                }
                DeliverImages();
                Warn(TurnLines.RemainingCancelled);
                return new TurnResult(TurnOutcome.Cancelled, finishReason, null, round, lastWarning);
            }

            var run = new ToolCallRun(tools, hooks, toolContext, _trace);
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                //a stopped turn reaches no further call, so an esc at one prompt ends the round and no later call can prompt or run
                if (ct.IsCancellationRequested) return CancelFrom(i);
                observer.OnToolCallStart(call);
                var toolSpan = _trace.Open(Trace.Tool, turnSpan);
                toolSpan.Set("name", call.Name);
                ToolResult result;
                try
                {
                    result = await run.RunAsync(call, ct, toolSpan.Id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    toolSpan.Dispose();
                    return CancelFrom(i);   //a cancel that lands mid-tool, Ctrl+C or esc
                }
                //a tool_result hook may rewrite the result the model reads, a throwing handler leaves it unchanged. the pictures ride the tool's own result
                var ran = result;
                if (ran.Prompted) promptedBy ??= call.Name;   //the tool's own result, so a handler that rewrites the text cannot clear it
                using (var resultSpan = _trace.Open(Trace.ToolResult, toolSpan.Id))
                {
                    result = await hooks.EmitToolResultAsync(new HookPayload(Call: call, Result: result));
                    resultSpan.Set("handlers", hooks.HandlerCount(HookEvent.ToolResult));
                    resultSpan.Set("replaced", ReferenceEquals(ran, result) ? 0 : 1);
                }
                if (agent is null) toolSpan.Set("seq", convo.Count);   //the result record's index, which AddToolResult is about to append
                toolSpan.Set("error", result.IsError ? 1 : 0);
                if (_trace.Enabled) toolSpan.Set("result_bytes", System.Text.Encoding.UTF8.GetByteCount(result.Text));
                toolSpan.Dispose();
                convo.AddToolResult(call.Id, result);
                //persist after AddToolResult, so a kill from here on still leaves the result on disk
                Persist(convo, observer);
                observer.OnToolResult(call, result);
                //a hook that refuses a picture says so with IsError, and a refused result delivers nothing
                if (ran.Images is { Count: > 0 } read && !result.IsError) roundImages.AddRange(read);
            }

            DeliverImages();

            //a stop at the round's last prompt ends the turn here, the next request would go out on the stopped turn and leave a truncated record
            if (ct.IsCancellationRequested)
            {
                observer.OnNotice("turn cancelled");
                lastWarning = "turn cancelled";
                return new TurnResult(TurnOutcome.Cancelled, finishReason, null, round, lastWarning);
            }

            //what was queued during the round goes in after its results and before the next request, tail content, so the prefix holds
            if (takeQueued?.Invoke() is { Count: > 0 } queued)
            {
                var records = new List<ChatMessage>(queued.Count);
                foreach (var typed in queued)
                {
                    //an end is the record its own dispatch builds, so it never takes the resume note and every reader knows it by Background
                    var record = typed.End is { } end
                        ? convo.BackgroundRecord(end.Number, end.Text, end.Gloss, end.IsError)
                        : convo.UserRecord(typed.Text, watch: typed.Watch);
                    convo.Append(record);
                    OnShown?.Invoke(record);
                    records.Add(record);
                }
                //a compaction's continuation carries an end as its head line, never its output
                delivered.AddRange(queued.Select(q => q.End is null ? q.Text : BackgroundTasks.HeadOf(q.Text)));
                Persist(convo, observer);
                foreach (var record in records) observer.OnQueuedDelivered(record);
            }
        }
    }

    //flush the conversation, a failed flush warns once through observer.OnWarning and doesn't end the turn or become the turn's error
    private void Persist(Conversation convo, ITurnObserver observer)
    {
        if (OnRoundPersisted is not { } persist) return;
        try { persist(convo); }
        catch (Exception ex)
        {
            if (!_flushWarned)
            {
                observer.OnFailure($"session flush failing: {ex.Message}; crash guarantee degraded");
                _flushWarned = true;
            }
        }
    }
}
