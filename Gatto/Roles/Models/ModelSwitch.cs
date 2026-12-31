using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Memory;

namespace Gatto.Roles.Models;

//the decision core's answer, mapped by the caller into the record the Repl sees, with the model and composition null on failure
internal sealed record ModelSwitchOutcome(
    bool Success, string ModelId, string? SystemText, int? ContextBudget,
    string? Message, Model? Model, Composition? Composition);

//where a /model switch goes: the name the next request carries, a refusal, or the serving machinery of the server gatto starts
internal enum SwitchRoute { ByName, Refuse, Serve }

//the decision core for /model, which persists the choice and returns the composition. it mutates no session state, so the caller applies the side effects
internal static class ModelSwitch
{
    //only gatto's own server has serving machinery. a listed or cloud endpoint switches by name, and any other is refused
    internal static SwitchRoute RouteOf(bool servedHere, bool listed, bool cloud) =>
        servedHere ? SwitchRoute.Serve : listed || cloud ? SwitchRoute.ByName : SwitchRoute.Refuse;

    //load, port guard, recompose and persist, without the probe, which the caller runs only after these succeed and nothing changed on a failure
    internal static ModelSwitchOutcome Decide(
        string modelsDir,
        string homePath,
        string requestedModelId,
        RoleFile role,
        IReadOnlyList<(string Path, string Content)> contextFiles,
        IReadOnlyDictionary<string, JsonElement?>? endpointThinking,
        string? currentBaseUrl,
        string? sessionId,
        //the seat's line about the guide, required so a switch cannot drop it in silence
        string? guideLine,
        string? cwd = null,
        //a delegate, since the index budget belongs to the model being switched to. the caller owns rooting, and null means memory is off
        Func<Model, MemoryIndex.LoadResult>? loadMemory = null,
        IReadOnlyList<(string Extension, string Line)>? policyLines = null,
        //the held skills cut at the window of the model being switched to, null when the list is off
        Func<Model, (IReadOnlyList<Gatto.Core.Skills.SkillRow> Rows, int LeftOut)>? cutSkills = null,
        //the port of the model's address in this session, its live record's or the session's own, which the guard reads in place of its profile's
        Func<Model, int?>? addressPort = null,
        //each extension's block for the seat the incoming model makes, read by the caller, which holds the providers and the warning sink
        Func<Model, IReadOnlyList<(string Extension, string Text)>>? contextBlocks = null)
    {
        //load the model, and on failure nothing must change
        Model model;
        try { model = Model.Load(modelsDir, requestedModelId); }
        catch (GattoConfigException ex)
        {
            return new ModelSwitchOutcome(false, requestedModelId, null, null, ex.Message, null, null);
        }

        //refuse a model on another port, since the client's base url is fixed at construction and a live swap would talk to the wrong server
        var sessionPort = Uri.TryCreate(currentBaseUrl, UriKind.Absolute, out var bu) ? bu.Port : -1;
        if ((addressPort?.Invoke(model) ?? model.Profile.Port) != sessionPort)
            return new ModelSwitchOutcome(false, requestedModelId, null, null,
                $"{model.Id}'s profile names port {model.Profile.Port}, and this session is on {currentBaseUrl}. " +
                $"Open it with gatto -m {model.Id} in a new session.",
                null, null);

        //recompose against the new model, with the role, the gates and the context files unchanged, since gates come from the role file
        var memory = loadMemory?.Invoke(model) ?? new MemoryIndex.LoadResult(null, 0);
        var cut = cutSkills?.Invoke(model);
        var comp = RoleComposition.Compose(role, model, contextFiles, endpointThinking, model.Id, Gatto.Core.OsWords.Name(), sessionId, cwd: cwd, guideLine: guideLine, date: DateTime.Now,
            memoryIndex: memory.Text, memoryTruncatedLines: memory.TruncatedLines, skills: cut?.Rows, skillsLeftOut: cut?.LeftOut ?? 0, policyLines: policyLines,
            contextBlocks: contextBlocks?.Invoke(model));

        //the caller persists and recomposes after the server work, so a failed start never leaves the default model written for weights that never loaded
        return new ModelSwitchOutcome(true, model.Id, comp.SystemText, model.Profile.Context, null,
            model, comp);
    }

    //commit a decision that was already made and proven, separate from Decide so the caller can put the serving change between them
    internal static string? Persist(string homePath, string endpoint, string? owner, string modelId)
    {
        try { CompanionDefaults.SetModel(homePath, endpoint, owner, modelId); return null; }
        catch (GattoConfigException ex) { return $"could not persist the model choice: {ex.Message}"; }
    }

    //the loaded model when it genuinely disagrees with the armed one, shared with the launch probe so both call the same mismatch
    internal static ServingName? DescribeProbe(Model armed, LoadedModel? loaded, string modelsDir)
    {
        if (Model.MatchesLoaded(armed, loaded) is not false) return null;   //anything that isn't a clear disagreement returns null

        //the server holding another file of this same model is no mismatch, since switching quant leaves the old one running. another model's weights still are
        if (loaded?.ModelPath is { Length: > 0 } held
            && armed.Profile.Files.Any(f => Same(f.Path, held)))
            return null;

        //name the loaded weights by the model id that claims them, since a 90-character path is illegible, and fall back to the file name
        var claimed = Model.ListIds(modelsDir)
            .Select(id => { try { return Model.Load(modelsDir, id); } catch (Exception) { return null; } })
            .FirstOrDefault(p => p is not null && Claims(p, loaded));

        //the name and whether it is on the shelf come out of this one listing, so no caller asks the shelf again
        var servingId = claimed
            //a false answer from MatchesLoaded implies a path, but this stays null-safe since the invariant lives in another method
            ?.Id ?? (loaded?.ModelPath is { Length: > 0 } p ? Path.GetFileNameWithoutExtension(p) : null);

        return servingId is { Length: > 0 } name ? new ServingName(name, claimed is not null) : null;
    }

    //a quant is a setting, so any file of the model's list claims the served weights, not the active one only
    private static bool Claims(Model p, LoadedModel? loaded) =>
        Model.MatchesLoaded(p, loaded) == true
        || loaded?.ModelPath is { Length: > 0 } held && p.Profile.Files.Any(f => Same(f.Path, held));

    //the loaded name and whether a user can type it, since a file stem names no model and offering it would be false
    internal readonly record struct ServingName(string Name, bool OnTheShelf);

    //two paths naming the same file, compared normalized and case-insensitively, with a malformed path answering no instead of throwing
    private static bool Same(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), Gatto.Core.PathCase.Comparison); }
        catch (Exception) { return false; }
    }
}
