using System.Text.Json;

namespace Gatto.Tests.Fakes;

//responses api streams in the shapes a provider sends, every id, name and ciphertext invented
internal static class ResponsesStreams
{
    private static string Q(string s) => JsonSerializer.Serialize(s);

    private static string Ev(string type, string rest) =>
        $"event: {type}\ndata: {{\"type\":\"{type}\",\"sequence_number\":0{(rest.Length > 0 ? "," + rest : "")}}}\n\n";

    private static string Head(string model = "model-a") =>
        Ev("response.created", "\"response\":{\"id\":\"resp-1\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":" + Q(model)
            + ",\"output\":[],\"prompt_cache_key\":\"key-1\",\"safety_identifier\":\"safety-1\",\"usage\":null}")
        + Ev("response.in_progress", "\"response\":{\"id\":\"resp-1\",\"status\":\"in_progress\",\"model\":" + Q(model) + ",\"output\":[]}");

    private const string Usage = "{\"input_tokens\":22,\"input_tokens_details\":{\"cached_tokens\":4,\"cache_write_tokens\":0},\"output_tokens\":5,\"output_tokens_details\":{\"reasoning_tokens\":0},\"total_tokens\":27}";

    private static string Tail(string output, string type = "response.completed", string status = "completed", string extra = "") =>
        Ev(type, "\"response\":{\"id\":\"resp-1\",\"status\":" + Q(status) + ",\"model\":\"model-a\",\"output\":[" + output + "],\"usage\":" + Usage + extra + "}");

    private static string MessageItem(string id, string text, string phase, bool done) =>
        "{\"type\":\"message\",\"id\":" + Q(id) + ",\"role\":\"assistant\",\"status\":" + Q(done ? "completed" : "in_progress")
        + ",\"content\":[" + (done ? "{\"type\":\"output_text\",\"text\":" + Q(text) + ",\"annotations\":[],\"logprobs\":[]}" : "") + "],\"phase\":" + Q(phase) + "}";

    //a message item from its opening to its close, the text split as given
    private static string Message(int at, string id, string phase, params string[] deltas)
    {
        var text = string.Concat(deltas);
        var s = Ev("response.output_item.added", $"\"output_index\":{at},\"item\":" + MessageItem(id, "", phase, false))
            + Ev("response.content_part.added", $"\"item_id\":{Q(id)},\"output_index\":{at},\"content_index\":0,\"part\":{{\"type\":\"output_text\",\"text\":\"\",\"annotations\":[],\"logprobs\":[]}}");
        foreach (var d in deltas)
            s += Ev("response.output_text.delta", $"\"item_id\":{Q(id)},\"output_index\":{at},\"content_index\":0,\"delta\":{Q(d)},\"logprobs\":[],\"obfuscation\":\"x1y2\"");
        return s + Ev("response.output_text.done", $"\"item_id\":{Q(id)},\"output_index\":{at},\"content_index\":0,\"text\":{Q(text)},\"logprobs\":[]")
            + Ev("response.content_part.done", $"\"item_id\":{Q(id)},\"output_index\":{at},\"content_index\":0,\"part\":{{\"type\":\"output_text\",\"text\":{Q(text)},\"annotations\":[],\"logprobs\":[]}}")
            + Ev("response.output_item.done", $"\"output_index\":{at},\"item\":" + MessageItem(id, text, phase, true));
    }

    //the done item carries the filled summary and a longer ciphertext than the added one, and a status the stored item drops
    public static string ReasoningDone(string id, string summary) =>
        "{\"type\":\"reasoning\",\"id\":" + Q(id) + ",\"summary\":" + (summary.Length > 0 ? "[{\"type\":\"summary_text\",\"text\":" + Q(summary) + "}]" : "[]")
        + ",\"content\":[],\"encrypted_content\":\"ciphertext-done-" + id + "\",\"status\":\"completed\"}";

    private static string Reasoning(int at, string id, string summary)
    {
        var s = Ev("response.output_item.added", $"\"output_index\":{at},\"item\":{{\"type\":\"reasoning\",\"id\":{Q(id)},\"summary\":[],\"content\":[],\"encrypted_content\":\"short\"}}");
        if (summary.Length > 0)
            s += Ev("response.reasoning_summary_part.added", $"\"item_id\":{Q(id)},\"output_index\":{at},\"summary_index\":0,\"part\":{{\"type\":\"summary_text\",\"text\":\"\"}}")
                + Ev("response.reasoning_summary_text.delta", $"\"item_id\":{Q(id)},\"output_index\":{at},\"summary_index\":0,\"delta\":{Q(summary)},\"obfuscation\":\"z9\"")
                + Ev("response.reasoning_summary_text.done", $"\"item_id\":{Q(id)},\"output_index\":{at},\"summary_index\":0,\"text\":{Q(summary)}")
                + Ev("response.reasoning_summary_part.done", $"\"item_id\":{Q(id)},\"output_index\":{at},\"summary_index\":0,\"part\":{{\"type\":\"summary_text\",\"text\":{Q(summary)}}}");
        return s + Ev("response.output_item.done", $"\"output_index\":{at},\"item\":" + ReasoningDone(id, summary));
    }

    private static string CallItem(string id, string callId, string name, string args, bool done) =>
        "{\"type\":\"function_call\",\"id\":" + Q(id) + ",\"call_id\":" + Q(callId) + ",\"name\":" + Q(name) + ",\"arguments\":" + Q(done ? args : "")
        + ",\"status\":" + Q(done ? "completed" : "in_progress") + "}";

    //a call opens with its id and name, its arguments come as fragments, and the whole arguments come again at the close
    private static string Call(int at, string id, string callId, string name, params string[] fragments)
    {
        var args = string.Concat(fragments);
        var s = Ev("response.output_item.added", $"\"output_index\":{at},\"item\":" + CallItem(id, callId, name, args, false));
        foreach (var f in fragments)
            s += Ev("response.function_call_arguments.delta", $"\"item_id\":{Q(id)},\"output_index\":{at},\"delta\":{Q(f)},\"obfuscation\":\"q7\"");
        return s + Ev("response.function_call_arguments.done", $"\"item_id\":{Q(id)},\"output_index\":{at},\"arguments\":{Q(args)}")
            + Ev("response.output_item.done", $"\"output_index\":{at},\"item\":" + CallItem(id, callId, name, args, true));
    }

    private static FakeResponse Frames(params string[] events) => new(Frames: events);

    public static FakeResponse Pong() =>
        Frames(Head(), Message(0, "msg-1", "final_answer", "pong"), Tail(MessageItem("msg-1", "pong", "final_answer", true)));

    public static FakeResponse OneCall(string name = "read_file") =>
        Frames(Head(), Call(0, "fc-1", "call-1", name, "{\"", "path", "\":\"", "notes", ".txt", "\"}"),
            Tail(CallItem("fc-1", "call-1", name, "{\"path\":\"notes.txt\"}", true)));

    public static FakeResponse SplitSentence() =>
        Frames(Head(), Message(0, "msg-1", "final_answer", "17 ", "×", " 23", " = ", "**", "391", "**", "."), Tail(""));

    public static FakeResponse SummaryAndReasoning() =>
        Frames(Head(), Reasoning(0, "rs-1", "**Checking factors**"), Message(1, "msg-1", "final_answer", "391"), Tail(ReasoningDone("rs-1", "**Checking factors**")));

    public static FakeResponse ReasoningNoSummary() =>
        Frames(Head(), Reasoning(0, "rs-1", ""), Message(1, "msg-1", "final_answer", "brown"), Tail(""));

    public static FakeResponse ReasoningOnly() =>
        Frames(Head(), Reasoning(0, "rs-1", ""), Tail(ReasoningDone("rs-1", "")));

    public static FakeResponse ReasoningThenCall(string name = "read_file", string args = "{\"path\":\"plan.txt\"}") =>
        Frames(Head(), Reasoning(0, "rs-1", "**Reading the file**"), Call(1, "fc-1", "call-1", name, args[..3], args[3..]), Tail(""));

    public static FakeResponse TwoCalls(string name = "read_file", string argsA = "{\"path\": \"a.txt\"}", string argsB = "{\"path\": \"b.txt\"}") =>
        Frames(Head(), Reasoning(0, "rs-1", "**Reading both**"), Call(1, "fc-1", "call-1", name, argsA), Call(2, "fc-2", "call-2", name, argsB), Tail(""));

    public static FakeResponse CommentaryThenCall(string name = "read_file", string args = "{\"path\":\"notes.txt\"}") =>
        Frames(Head(), Message(0, "msg-1", "commentary", "I’m about to read ", "`notes.txt`."), Call(1, "fc-1", "call-1", name, args), Tail(""));

    private const string Busy = "{\"message\":\"the provider is busy\",\"type\":\"service_unavailable_error\",\"param\":null,\"code\":\"server_is_overloaded\"}";

    private static string Failure() =>
        Ev("error", "\"error\":" + Busy) + Ev("response.failed", "\"response\":{\"id\":\"resp-1\",\"status\":\"failed\",\"output\":[],\"error\":" + Busy + "}");

    public static FakeResponse FailedBeforeOutput() => Frames(Head(), Failure());

    public static FakeResponse FailedAfterOutput() =>
        Frames(Head(), Ev("response.output_item.added", "\"output_index\":0,\"item\":" + MessageItem("msg-1", "", "final_answer", false)),
            Ev("response.output_text.delta", "\"item_id\":\"msg-1\",\"output_index\":0,\"content_index\":0,\"delta\":\"par\",\"obfuscation\":\"x\""), Failure());

    public static FakeResponse FailedWith(string error) => Frames(Head(), Ev("error", "\"error\":" + error));

    public static FakeResponse Incomplete() =>
        Frames(Head(), Message(0, "msg-1", "final_answer", "half"), Tail("", "response.incomplete", "incomplete", ",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}"));

    //a call opened and given half its arguments when the provider's output budget ran out
    public static FakeResponse IncompleteMidCall() =>
        Frames(Head(), Message(0, "msg-1", "commentary", "writing"),
            Ev("response.output_item.added", "\"output_index\":1,\"item\":" + CallItem("fc-1", "call-1", "write_file", "", false)),
            Ev("response.function_call_arguments.delta", "\"item_id\":\"fc-1\",\"output_index\":1,\"delta\":" + Q("{\"path\":\"a.txt\",\"content\":\"half") + ",\"obfuscation\":\"q7\""),
            Tail("", "response.incomplete", "incomplete", ",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}"));

    //the same call closed by the provider with its status incomplete
    public static FakeResponse IncompleteCallClosed() =>
        Frames(Head(),
            Ev("response.output_item.added", "\"output_index\":0,\"item\":" + CallItem("fc-1", "call-1", "write_file", "", false)),
            Ev("response.function_call_arguments.delta", "\"item_id\":\"fc-1\",\"output_index\":0,\"delta\":" + Q("{\"path\":\"a.txt\"") + ",\"obfuscation\":\"q7\""),
            Ev("response.output_item.done", "\"output_index\":0,\"item\":{\"type\":\"function_call\",\"id\":\"fc-1\",\"call_id\":\"call-1\",\"name\":\"write_file\",\"arguments\":"
                + Q("{\"path\":\"a.txt\"") + ",\"status\":\"incomplete\"}"),
            Tail("", "response.incomplete", "incomplete", ",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}"));

    public static FakeResponse EmptyMessageThenMessage() =>
        Frames(Head(), Message(0, "msg-0", "commentary"), Message(1, "msg-1", "final_answer", "pong"), Tail(""));

    //a failure event with no error event before it, its error as the provider wrote it
    public static FakeResponse FailedAlone(string error) =>
        Frames(Head(), Ev("response.failed", "\"response\":{\"id\":\"resp-1\",\"status\":\"failed\",\"output\":[],\"error\":" + error + "}"));

    public static FakeResponse UnknownEvent() =>
        Frames(Head(), Ev("response.something_new", "\"value\":1"), Message(0, "msg-1", "final_answer", "pong"), Tail(""));

    //a message that never reaches its close, the connection going quiet mid-answer
    public static FakeResponse Cut() =>
        new(Frames: new[] { Head(), Ev("response.output_item.added", "\"output_index\":0,\"item\":" + MessageItem("msg-1", "", "final_answer", false)),
            Ev("response.output_text.delta", "\"item_id\":\"msg-1\",\"output_index\":0,\"content_index\":0,\"delta\":\"par\",\"obfuscation\":\"x\"") });
}
