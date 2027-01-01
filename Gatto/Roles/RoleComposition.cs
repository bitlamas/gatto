using System.Globalization;
using System.Text.Json;
using Gatto.Core;
using Gatto.Roles.Models;

namespace Gatto.Roles;

//what composing a role, its model and the context files gives the caller: the system prompt and the settings for the request
public sealed record Composition(
    IReadOnlySet<string> Gates,
    string SystemText,
    ThinkingLevel Thinking,
    JsonElement? Sampling,
    JsonElement? ThinkingBody,
    string? ThinkingSuffix,
    bool RepairArmed,
    //the values the text was composed from, so a resume can say what changed without composing again
    Gatto.Core.Client.BaselineSources Sources,
    //the same text split by source, so /context can count each part
    IReadOnlyList<Gatto.Core.Loop.ContextPartText>? SystemParts = null)
{
    //the rows the skills block took, empty when no block was composed, which /skills reads to say what the model was told
    public IReadOnlyList<Gatto.Core.Skills.SkillRow> ListedSkills { get; init; } = [];

    //where each block of the text ends, which the session keeps beside the text
    public IReadOnlyList<Gatto.Core.Client.SystemPartMark> PartMarks { get; init; } = [];
}

//role x model x context files, pure and total so /role and /compact can recompose through it
public static class RoleComposition
{
    //the model is the mind and gatto the body, so a model asked who it is answers with its own name and where it runs. don't reword without a gate
    public static string IdentityLine(string modelName, string os) =>
        $"You are {modelName}, running through gatto, a local agent harness, on {os}. Use the provided tools; keep answers grounded in what you actually read or ran.";

    //the one line under the identity, the tool's voice. the shell is named by the shell tool and the OS by the identity line. don't reword without a gate
    public const string BasePrompt = "Be direct; say what you conclude, and when you are unsure say so.";

    //what sends a question on gatto to the guide role, since a model answers one from memory when nothing says otherwise. page is the one it reads itself. don't reword without a gate
    public static string GuideLine(string page) =>
        "You run inside gatto, a terminal program. When the user asks about gatto itself, by name or as this program, you or here "
        + "(what it can do, its commands, settings, models, web search, memory, permissions, problems, how to continue, name or shorten a "
        + "conversation), call run_agent with the role guide and the user's question before you answer, and never answer it from memory. Every other question, on git, code, another program "
        + "or the user's own project, you answer yourself, without the guide. One exception: when the user asks you to write or change an "
        + $"extension or a tool for gatto, read {page} whole yourself, then write it.";

    //the heading says what the block is and who wrote it, so the model doesn't read its own notes as instructions
    private const string MemoryHeading = "## Memory (project notes gatto keeps between sessions):";

    //the staleness caveat, next to the notes rather than in the tool's description so a model meets it as it reads a fact
    private const string MemoryStaleness =
        "[notes were true when written — verify a path, flag, or version before relying on one]";

    //the block names its own directory absolutely, since a relative-looking path gets resolved against the user's home. omitted when cwd is null
    private static string MemoryLocation(string root) =>
        $"[stored in {Gatto.Core.Memory.MemoryDir.DirFor(root)} — one file per fact]";

    //the index comes from the caller, so Compose reads no file, and the block is omitted when null. a mid-session memory_write must never move the prefix
    public static Composition Compose(
        RoleFile role,
        Model? model,
        IReadOnlyList<(string Path, string Content)> contextFiles,
        IReadOnlyDictionary<string, JsonElement?>? endpointThinkingMap,
        //the model string the first line names, the profile id on a local endpoint and the endpoint's own string on a cloud one
        string modelName,
        string os,
        //the session the prompt names last, null for a composition that belongs to no session, the audition's prefix read
        string? sessionId,
        //required, and null means no working-directory line, since an optional parameter is one a call site can silently omit
        string? cwd,
        //required for the same reason, the line that sends a question on gatto to its guide, null for a child and for a seat that cannot follow it
        string? guideLine,
        DateTime? date = null,
        string? memoryIndex = null,
        int memoryTruncatedLines = 0,
        //the rows the caller cut from the held set, so Compose reads no folder, and the count the budget left out
        IReadOnlyList<Gatto.Core.Skills.SkillRow>? skills = null,
        int skillsLeftOut = 0,
        IReadOnlyList<(string Extension, string Line)>? policyLines = null,
        //the level saved for a model with no profile, a cloud model, read after the profile so a local model's order is unchanged
        ThinkingLevel? savedEffort = null,
        //each extension's block of prefix text, already read, so Compose reads nothing
        IReadOnlyList<(string Extension, string Text)>? contextBlocks = null)
    {
        //the gates are the role's, matched case-insensitively
        var gates = new HashSet<string>(role.Gates, StringComparer.OrdinalIgnoreCase);

        //the date is passed in by the caller so Compose stays pure, formatted in ISO order with the invariant culture
        var dateLine = date is { } d
            ? $"Today's date: {d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}."
            : null;

        //the working directory is caller-supplied and composed once, an environment fact, so the model is told where it is. null means no line
        var cwdLine = string.IsNullOrWhiteSpace(cwd) ? null : $"Working directory: {cwd}.";
        var envParts = new[] { dateLine, cwdLine }.Where(p => p is not null).ToArray();
        var envLine = envParts.Length == 0 ? null : string.Join("\n", envParts);

        //the memory block goes after the context files with only the session line behind it. it is built outside the whitespace filter since an empty index still renders its truncation note
        var memoryBlock = memoryIndex is null
            ? null
            : MemoryHeading + "\n"
              + (string.IsNullOrWhiteSpace(cwd) ? "" : MemoryLocation(cwd) + "\n")
              + MemoryStaleness + "\n" + memoryIndex
              + (memoryTruncatedLines > 0 ? "\n" + Gatto.Core.Memory.MemoryIndex.LeftOutLine(memoryTruncatedLines) : "");

        //every extension's policy line, in one block ordered by extension name. the block sits upstream of the context files, so the user's own notes keep the last word
        var policyOrdered = (policyLines ?? Array.Empty<(string Extension, string Line)>()).OrderBy(p => p.Extension, StringComparer.Ordinal).ToList();
        var policyBlock = policyOrdered.Count == 0 ? null : string.Join("\n", policyOrdered.Select(p => p.Line));

        //capped here so no composition sends a block uncut, in order of extension name as the policy lines are
        var blocks = (contextBlocks ?? [])
            .Select(b => (b.Extension, Text: Gatto.Core.Home.ContextBlocks.Capped(b.Text)))
            .Where(b => b.Text is not null)
            .OrderBy(b => b.Extension, StringComparer.Ordinal)
            .Select(b => new Gatto.Core.Client.ContextBlockMark(b.Extension, b.Text!)).ToList();

        //fixed order, empty parts skipped. the date sits before any model/role text so model and role keep the last word. each block keeps the source /context names it by, null for an extension's, which it reads from the sources
        var labelled = new (string? Label, string? Detail, string? Text)[]
            {
                //a raw role leaves out the three blocks gatto writes on its own, and every block the user or a file supplies stays
                ("system prompt", null, role.Raw ? null : IdentityLine(modelName, os) + "\n" + BasePrompt), ("system prompt", null, role.Raw ? null : envLine),
                ("system prompt", null, role.Raw ? null : guideLine),
                ("model folder", null, model?.SystemAppend), ("role", role.Name, role.Append),
                (null, null, policyBlock),
            }
            .Where(p => !string.IsNullOrWhiteSpace(p.Text))
            .Select(p => (Label: p.Label, Detail: p.Detail, Text: p.Text!))
            .Concat(contextFiles.Select(f => (Label: (string?)"context files", Detail: (string?)$"{contextFiles.Count}", Text: $"## Context: {f.Path}\n{f.Content}")))
            .ToList();
        //a raw role and a seat that cannot read a file get no list, since the list is a pointer to files read with read_file
        IReadOnlyList<Gatto.Core.Skills.SkillRow> listed = !role.Raw && (role.Tools is null || role.Tools.Contains("read_file")) ? skills ?? [] : [];
        if (Gatto.Core.Skills.SkillList.Block(listed, skillsLeftOut) is { } skillsBlock) labelled.Add(("skills", $"{listed.Count}", skillsBlock));
        else listed = [];
        if (memoryBlock is not null) labelled.Add(("memory index", null, memoryBlock));
        //after the index and before the session line
        foreach (var b in blocks) labelled.Add((null, null, b.Text));
        //last, so a second session in the same project re-reads this line and not the head before it. a raw role keeps it, it serves the user's tooling
        if (sessionId is { Length: > 0 }) labelled.Add(("session", null, Gatto.Core.Loop.Compactor.SessionLine(sessionId)));
        var systemText = string.Join(Gatto.Core.Loop.ContextCount.BlockGap, labelled.Select(p => p.Text));
        var marks = labelled.Select(p => new Gatto.Core.Client.SystemPartMark(p.Label, p.Detail, p.Text.Length)).ToList();

        //the role's request wins, then an effort saved for a non-local endpoint, then the model's own default_effort, then Medium
        var effective = role.ThinkingRequested ?? savedEffort ?? model?.Profile.DefaultEffort ?? ThinkingLevel.Medium;

        //the model map wins, the endpoint map is the cloud path. a prompt_suffix goes on the user message, since the request body can't express it
        var map = model?.Profile.Thinking ?? endpointThinkingMap;
        var (thinkingBody, thinkingSuffix) = Thinking.ResolveEntry(map, effective);

        //the level reported is the one ResolveEntry resolved to, since a map with a gap would otherwise show a level the wire never sends
        var thinking = Thinking.LandedLevel(map, effective) ?? effective;

        //sampling is a property of the model, so the profile's goes into every request to it, and a role carries none
        return new Composition(
            gates,
            systemText,
            thinking,
            model?.Profile.Sampling,
            thinkingBody,
            thinkingSuffix,
            model?.Repair is not null,
            new Gatto.Core.Client.BaselineSources(
                role.Raw ? null : date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),   //a raw text holds no date, so a resume must not tell the model one
                memoryIndex,
                contextFiles.Select(f => new Gatto.Core.Client.ContextFileMark(f.Path, Gatto.Core.Client.BaselineMarks.Sha256Hex(f.Content))).ToList(),
                policyOrdered.Select(p => new Gatto.Core.Client.PolicyMark(p.Extension, p.Line)).ToList(),
                Gatto.Core.Client.BaselineMarks.Sha256Hex(role.Append ?? ""),
                Gatto.Core.Client.BaselineMarks.Sha256Hex(model?.SystemAppend ?? ""),
                listed.Count == 0 ? null
                    : listed.Select(r => new Gatto.Core.Client.SkillRowMark(r.Name, r.Path, Gatto.Core.Client.BaselineMarks.Sha256Hex(Gatto.Core.Skills.SkillList.RowText(r)))).ToList(),
                blocks.Count == 0 ? null : blocks),
            Gatto.Core.Loop.ContextCount.SystemParts(systemText, marks) ?? [])
        { ListedSkills = listed, PartMarks = marks };
    }
}
