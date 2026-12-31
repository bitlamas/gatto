using System.Text.Json;

namespace Gatto.Core.Client;

public sealed record ToolCall(string Id, string Name, string ArgumentsJson);
public sealed record Usage(int PromptTokens, int CompletionTokens, int? CachedTokens = null);   //cached is the part of the prompt a cloud server read from its cache, null when it says nothing
public sealed record ToolSpec(string Name, string Description, JsonElement ParametersSchema);
public sealed record ChatMessage(string Role, string? Content,
    IReadOnlyList<ToolCall>? ToolCalls = null, string? ToolCallId = null,
    string? GattoRole = null, bool IsError = false, string? Gloss = null,
    DateTime? Ts = null,
    Usage? Usage = null, string? Timings = null,
    //this turn's reasoning, kept and resent in history so a model that conditions on prior thinking keeps reasoning
    string? ReasoningContent = null,
    //control tokens Strip removed from this message, evidence only, written above zero and added to across resumes
    int Stripped = 0,
    //images the user attached, held as references, null when there are none so content stays a plain string
    IReadOnlyList<ImageRef>? Images = null,
    //where an edit landed in its file, display only, written to the session and never into a request
    Gatto.Core.Client.EditView? View = null,
    //the note a resume carried on this message, sent ahead of the typed text and never shown
    Gatto.Core.Client.SessionUpdate? Update = null,
    //how the request that produced this reply was cut, set only when something was, so a resume cuts its first request the same way
    Gatto.Core.Client.ShapeMark? Shape = null,
    //the number of the background task whose end this user-role record carries, so a reader tells it from the user's own words
    int? Background = null,
    //the file a watched letter was read from, set by the watch alone, so a reader tells a letter from typed words without parsing its text
    string? Watch = null,
    //the tool whose read put these images here, so a reader tells gatto's image record from the user's words without parsing its text
    string? By = null,
    //the name the provider answered under when it differs from the one requested, drawn and recorded and never sent back
    string? ServedModel = null,
    //the skill the user invoked by name, so the screen draws the typed row and a compaction keeps where the skill is, never its body
    SkillMark? Skill = null,
    //the round's output items in order on the responses wire, reasoning whole and messages and calls as stubs, never stripped and never sent on the chat wire
    string? OutputItems = null,
    //the line typed when a command sent a prompt in its place, for the screen and the gist alone. a compaction keeps the prompt, which is in no file to read again
    string? Typed = null);

//what a user record that invoked a skill names: the skill, its SKILL.md and the argument typed, null when none was
public sealed record SkillMark(string Name, string Path, string? Argument);
public sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolSpec>? Tools = null,
    JsonElement? SamplingOverrides = null, JsonElement? BodyOverrides = null,
    //none keeps the tools listed, so the prompt's prefix holds, while the model may not call one
    string? ToolChoice = null,
    //resends this round has spent, so a reply cut part way and asked for again counts toward the same limit
    int Tried = 0);

public abstract record StreamEvent
{
    public sealed record TextDelta(string Text) : StreamEvent;
    public sealed record ReasoningDelta(string Text) : StreamEvent;
    //prefill progress from llama-server when the request asks for return_progress, it arrives before any delta
    public sealed record PromptProgress(long Total, long Processed) : StreamEvent;
    //a tool call being assembled, the partial arguments are raw mid-stream JSON and must be treated as unparseable text
    public sealed record ToolCallDelta(string? Name = null, string? PartialArguments = null, int Index = 0) : StreamEvent;
    public sealed record ToolCallReady(ToolCall Call) : StreamEvent;
    //the Timings argument defaults to null so existing 2-arg call sites stay source-compatible
    public sealed record Finished(string? FinishReason, Usage? Usage, string? Timings = null, string? ServedModel = null, string? Items = null) : StreamEvent;
    //said is the provider's own sentence when it ended the stream with a failure, null when the stream just stopped
    public sealed record Truncated(string? Said = null) : StreamEvent
    {
        public string Body { get; init; } = "";   //the failure's payload, empty when the stream just stopped
        public Resend? Again { get; init; }   //the endpoint's word on asking again, set only once the model wrote something
        public int Tried { get; init; }
    }
    //the server failed the request before the model wrote anything, and the same bytes go out again after the wait
    public sealed record Waiting(int Tried, int Of, TimeSpan Wait, string Said) : StreamEvent;
}
