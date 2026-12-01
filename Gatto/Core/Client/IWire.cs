using System.Text.Json;

namespace Gatto.Core.Client;

//the request shape one endpoint speaks: where a request goes, what its body holds, and how its stream reads
internal interface IWire
{
    string Path { get; }   //appended to the base url
    string Body(ChatRequest request, ImageCache images, Action<string>? onImageUnavailable, SpecialTokenEscape? escape, string? cacheKey);
    IWireReader Reader(ChatRequest request, SpecialTokenEscape? escape);
    GattoHttpStatusException? Refused(ChatRequest request, int status, string body, string display);   //a wire's own reading of a refused status, null for the generic one
}

//one request's stream, read a payload at a time, and the values the client reads after the last one
internal interface IWireReader
{
    void Read(JsonElement root, List<StreamEvent> into);   //one payload's display events in order, and nothing more from a payload it rejects
    bool Ended { get; }            //the stream reached its own end, so a close after it is not a cut
    bool Failed { get; }           //a failure event arrived
    string? FailedPayload { get; } //that event's payload, read by the client the way a refused body is
    string? ModelSeen { get; }     //the model name the last payload named, null when it named none
    string? FinishReason { get; }
    Usage? Usage { get; }
    JsonElement? UsageRaw { get; }
    string? Timings { get; }
    IReadOnlyList<ToolCall> Calls { get; }   //complete calls, in index order
    string? Items { get; }
}
