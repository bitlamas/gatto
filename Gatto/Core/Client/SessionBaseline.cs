using System.Security.Cryptography;
using System.Text;
using Gatto.Core.Client;

namespace Gatto.Core.Client;

public sealed record ToolMark(string Name, string Sha256);
public sealed record ContextFileMark(string Path, string Sha256);
public sealed record PolicyMark(string Extension, string Line);
//one extension's context block as composed, after the cap
public sealed record ContextBlockMark(string Extension, string Text);
//one row of the skills list as composed, hashed over its two lines, so an edit to a body alone moves no mark
public sealed record SkillRowMark(string Name, string Path, string Sha256);
//one block of the composed system text and its length in characters, in the order of the text. the label is the row /context counts it on, null for an extension's block, which the sources name
public sealed record SystemPartMark(string? Label, string? Detail, int Length);
public sealed record ThinkingMark(string? Level, string? BodyJson)
{
    //held compact, so a session record stays on one line and a body read back equals the live one however the profile indented it
    public string? BodyJson { get; init; } = CompactJson(BodyJson);

    public static string? CompactJson(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms)) doc.RootElement.WriteTo(w);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (System.Text.Json.JsonException) { return json; }   //not JSON is kept as given, the writer refuses it where it always did
    }
}

//what the system message was composed from, the values a resume compares to say what changed
public sealed record BaselineSources(
    string? Date, string? Memory,
    IReadOnlyList<ContextFileMark> ContextFiles, IReadOnlyList<PolicyMark> Policy,
    string RoleAppendSha256, string ModelAppendSha256,
    IReadOnlyList<SkillRowMark>? Skills = null,   //null and empty both mean no row, and a row the budget left out is no source
    IReadOnlyList<ContextBlockMark>? Blocks = null);   //null and empty both mean no block

public sealed record SessionBaseline(
    int Seq, string Role, string Model, string ReasoningHistory, ThinkingMark Thinking,
    IReadOnlyList<ToolMark> Tools, BaselineSources Sources,
    string? Endpoint = null,   //the endpoint name the session ran on, null only in a record written before the field existed
    IReadOnlyList<SystemPartMark>? Parts = null);   //where each part of the system text ends, so a replay counts the text it sends. null in a record that holds none

//a composed system text and the baseline it came from, built only in full, since a dropped baseline makes the next resume reset
public sealed record ComposedSystem(string Text, SessionBaseline? Baseline)
{
    //what the banner of this composition says in passing, null when it has nothing to say
    public Aside? Aside { get; init; }
}

//the note a resume carries to the model, with the values it brings the model up to
public sealed record SessionUpdate(string Text, BaselineSources Sources, int BaseSeq);

//a record compares a list member by reference, so the lists are compared here element by element and in order
public static class BaselineMarks
{
    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    //each tool hashed from the bytes the request writes for it, so a changed description or schema changes the mark
    public static IReadOnlyList<ToolMark> ToolsOf(IReadOnlyList<ToolSpec> specs) =>
        specs.Select(s => new ToolMark(s.Name, Sha256Hex(RequestJson.ToolBytes(s)))).ToList();

    public static bool SameTools(IReadOnlyList<ToolMark> a, IReadOnlyList<ToolMark> b) => a.SequenceEqual(b);
}
