using System.Text;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;

namespace Gatto.Roles.Audition.Work;

//stands between the loop and the watchdog, and keeps what the round in flight wrote. a call that never closed leaves its arguments in no record
internal sealed class RoundTexts(WorkWatchdog dog) : ITurnObserver
{
    private readonly StringBuilder _reasoning = new();
    private readonly StringBuilder _answer = new();
    private readonly SortedDictionary<int, (string Tool, StringBuilder Arguments)> _calls = [];

    private TextRepeat? _reasoned;
    private TextRepeat? _answered;
    private CallRepeat? _called;

    //the last call that started, the one that ran when the tool limit cut the turn
    public ToolCall? Started { get; private set; }

    //the longest finding of each kind over the rounds that ended
    public TurnReadings Found(CallCycle? cycle) => new(cycle, _reasoned, _answered, _called);

    //reads the round's texts and drops them. the caller ends the last round, which no event of the loop does
    public void EndRound()
    {
        _reasoned = Longer(_reasoned, Readings.RepeatAtEnd(_reasoning.ToString()));
        _answered = Longer(_answered, Readings.RepeatAtEnd(_answer.ToString()));
        foreach (var (tool, arguments) in _calls.Values)
            if (Readings.RepeatAtEnd(arguments.ToString()) is { } repeat && repeat.Span > (_called?.Arguments.Span ?? 0)) _called = new CallRepeat(tool, repeat);
        _reasoning.Clear();
        _answer.Clear();
        _calls.Clear();
    }

    private static TextRepeat? Longer(TextRepeat? a, TextRepeat? b) => (b?.Span ?? 0) > (a?.Span ?? 0) ? b : a;

    public void OnTextDelta(string text)
    {
        _answer.Append(text);
        dog.OnTextDelta(text);
    }

    public void OnReasoningDelta(string text)
    {
        _reasoning.Append(text);
        dog.OnReasoningDelta(text);
    }

    //a piece of a call can come without its name, and then the one before it stands
    public void OnToolCallDelta(string? name = null, string? partialArguments = null, int index = 0)
    {
        if (!_calls.TryGetValue(index, out var call)) call = ("a tool", new StringBuilder());
        call.Arguments.Append(partialArguments);
        _calls[index] = (name ?? call.Tool, call.Arguments);
        dog.OnToolCallDelta(name, partialArguments, index);
    }

    public void OnToolCallsRecorded(IReadOnlyList<ToolCall> calls)
    {
        EndRound();
        dog.OnToolCallsRecorded(calls);
    }

    public void OnToolCallStart(ToolCall call)
    {
        Started = call;
        dog.OnToolCallStart(call);
    }

    public void OnPromptProgress(long total, long processed) => dog.OnPromptProgress(total, processed);
    public void OnToolResult(ToolCall call, ToolResult result) => dog.OnToolResult(call, result);
    public void OnUsage(Usage usage) => dog.OnUsage(usage);
    public void OnWarning(string message) => dog.OnWarning(message);
}
