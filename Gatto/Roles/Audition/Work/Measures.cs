using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Core.Tools;

namespace Gatto.Roles.Audition.Work;

//what a model did after a tool came back an error
internal enum AfterError { ChangedCall, SameCall, NoCall }

//a tool's error by its first line past the shell's own marker, with what the model wrote where no call followed, null when it wrote nothing
internal sealed record ToolError(string Tool, string Line, AfterError Then, string? Reply);

//the first request's read, with what the slot already held of the prompt, null when the server didn't say
internal sealed record FirstRead(int Tokens, double Rate, int? Held);

//what one turn took, from its messages, the server's own timings and the stream. null is a thing the server did not report, and counted is the token cap's own number, which holds a round that was cut
internal sealed record Measures(int Rounds, int Calls, int? Written, int Counted, int? Read, double? ReasoningShare, double? WriteRate, FirstRead? First,
    double? LaterRate, double? CacheShare, IReadOnlyList<ToolError> Errors, int? PeakContext, bool Elided, int Stripped, TimeSpan Wall)
{
    public static Measures Of(IReadOnlyList<ChatMessage> messages, WorkWatchdog dog, TimeSpan wall)
    {
        ChatMessage[] replies = [.. messages.Where(m => m.Role == "assistant")];
        Usage[] usages = [.. replies.Select(r => r.Usage).OfType<Usage>()];
        var prompts = replies.Select(r => ServerTimings.Prompt(r.Timings)).ToArray();

        var characters = dog.TextChars + dog.ReasoningChars + dog.CallChars;
        var later = prompts.Skip(1).OfType<PromptRead>().ToArray();
        var laterMs = later.Sum(p => p.Ms);
        //a request whose cache count is missing is no 0, it stays out of both sums
        var counted = prompts.OfType<PromptRead>().Where(p => p.Cached is not null).ToArray();
        var (held, sent) = (counted.Sum(p => (long)p.Cached!.Value), counted.Sum(p => (long)p.Tokens));

        return new Measures(
            Rounds: replies.Length,
            Calls: Transcript.AllCalls(messages).Count(),
            Written: usages.Length == 0 ? null : usages.Sum(u => u.CompletionTokens),
            Counted: dog.Generated,
            Read: usages.Length == 0 ? null : usages.Sum(u => u.PromptTokens),
            ReasoningShare: characters == 0 ? null : (double)dog.ReasoningChars / characters,
            WriteRate: ServerTimings.DecodeRate(replies.Select(r => r.Timings)),
            First: prompts.FirstOrDefault() is { Tokens: > 0, Ms: > 0 } first ? new FirstRead(first.Tokens, first.Tokens / (first.Ms / 1000.0), first.Cached) : null,
            LaterRate: laterMs > 0 ? later.Sum(p => (long)p.Tokens) / (laterMs / 1000.0) : null,
            CacheShare: held + sent > 0 ? (double)held / (held + sent) : null,
            Errors: [.. ErrorsIn(messages)],
            PeakContext: usages.Length == 0 ? null : usages.Max(u => u.PromptTokens + u.CompletionTokens),
            Elided: replies.Any(r => r.Shape is { ElidedThrough: > 0 }),
            Stripped: replies.Sum(r => r.Stripped),
            Wall: wall);
    }

    //each error with the next thing the model wrote, a call gatto cancelled being no error of a tool. a call like the one that failed is the same call again, whatever else stands beside it
    private static IEnumerable<ToolError> ErrorsIn(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not { Role: "tool", IsError: true } error || error.Content == LoopErrors.Cancelled) continue;
            var failed = messages.Take(i).SelectMany(m => m.ToolCalls ?? []).LastOrDefault(c => c.Id == error.ToolCallId);
            var next = messages.Skip(i + 1).FirstOrDefault(m => m.Role == "assistant");
            var then = next?.ToolCalls is not { Count: > 0 } calls ? AfterError.NoCall
                : failed is not null && calls.Any(c => Readings.Same(c, failed)) ? AfterError.SameCall : AfterError.ChangedCall;
            var line = (error.Content ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && l != ShellTool.StderrMarker) ?? "";
            yield return new ToolError(failed?.Name ?? "a tool", WorkFiles.Short(line, 300), then,
                then == AfterError.NoCall && !string.IsNullOrWhiteSpace(next?.Content) ? next.Content.Trim() : null);
        }
    }
}
