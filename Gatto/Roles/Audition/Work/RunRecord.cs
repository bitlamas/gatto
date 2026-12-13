using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gatto.Core.Client;

namespace Gatto.Roles.Audition.Work;

internal enum WorkOutcome { Done, NotDone, Cut, Failed, Stopped, NotAsked, NotRun }

internal enum RunEnd { Completed, Stopped, ServerDied }

//one run as run.json keeps it. the page and the list are made from this and nothing else
internal sealed record RunRecord(int Set, string Model, DateTimeOffset Started, RunEnd End, AuditionStamp Stamp, WorkLimits Limits, IReadOnlyList<TurnRecord> Turns)
{
    internal const string FileName = "run.json";
    private const int Version = 1;

    //where a run keeps a task's conversation and a turn's files, written the way a page links to them
    internal static string Conversation(string task) => $"transcripts/{task}.jsonl";
    internal static string Artifacts(string turn) => $"artifacts/{turn}/";

    //a null is written out, so a thing the server did not report is told from a file that lacks a key
    private static readonly JsonSerializerOptions Form = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    //the level asked for on the command line, null when none was. the stamp holds the one that was sent
    public string? Effort { get; init; }

    //the card the server runs on, null when neither its record nor the profile names one
    public string? Card { get; init; }

    //the PowerShell that ran, by its file's name
    public string? Shell { get; init; }

    //false when the service had 127.0.0.1 alone, null when no service started
    public bool? BothLoopbacks { get; init; }

    //the shell's own line when its call did not reach a service here, and then the service's task did not run
    public string? Unreached { get; init; }

    //the folder the tasks ran in, gone by now. what a model or a tool wrote can name it, and a page doesn't
    public string? Scratch { get; init; }

    public string ToJson()
    {
        var all = new JsonObject { ["record"] = Version };
        foreach (var (key, value) in JsonSerializer.SerializeToNode(this, Form)!.AsObject().ToArray()) all[key] = value?.DeepClone();
        return all.ToJsonString(Form) + "\n";
    }

    //null when the folder holds no record this gatto can read, and the caller names the folder
    public static RunRecord? Read(string folder)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(Path.Combine(folder, FileName))) is JsonObject all
                && all["record"] is JsonValue number && number.TryGetValue<int>(out var version) && version == Version
                ? all.Deserialize<RunRecord>(Form) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return null; }
    }
}

//one turn of a run. what its outcome doesn't have is null
internal sealed record TurnRecord(string Id, string Label, WorkOutcome Outcome)
{
    //which limit cut it, and how long that limit's clock had run
    public WorkStop? Cut { get; init; }
    public TimeSpan? Waited { get; init; }

    //the call that ran when the tool limit cut the turn
    public CutCall? CutCall { get; init; }

    //the loop's error for a failed turn, the shell's line or the sandbox's for one that didn't run
    public string? Line { get; init; }

    //what the task's check found first, when the turn ended on its own and is not done
    public string? FailedLine { get; init; }
    public bool DidNotRun { get; init; }

    //what is said of the files when the check decided nothing
    public string? Disk { get; init; }

    public string? LastMessage { get; init; }

    //where its conversation is, from the run's folder
    public string? Transcript { get; init; }
    public Measures? Measures { get; init; }
    public TurnReadings? Readings { get; init; }
    public IReadOnlyList<FailureShape> Shapes { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];

    //the turn's files stand for themselves beside an outcome the check didn't decide. null is a check that didn't run
    public static string DiskLine(WorkCheck? check) => check is null ? "the files it left were not checked"
        : $"the files it left: {(check.Done ? "the task's check holds" : check.FailedLine)}";
}

//a call as the model wrote it: its tool, its command or else its arguments on one line, and its timeout when it gave one
internal sealed record CutCall(string Tool, string Text, int? TimeoutMs)
{
    public static CutCall Of(ToolCall call)
    {
        var (text, timeout) = (call.ArgumentsJson, (int?)null);
        try
        {
            using var parsed = JsonDocument.Parse(call.ArgumentsJson);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (parsed.RootElement.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String) text = command.GetString()!;
                if (parsed.RootElement.TryGetProperty("timeout_ms", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetInt32(out var given)) timeout = given;
            }
        }
        catch (JsonException) { }
        return new CutCall(call.Name, WorkFiles.Short(text, 300), timeout);
    }
}
