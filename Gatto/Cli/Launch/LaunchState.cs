using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Session;
using Gatto.Core.Skills;
using Gatto.Core.Loop;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Memory;
using Gatto.Core.Tools;
using Gatto.Repl;
using Gatto.Repl.Prompts;
using Gatto.Roles;
using Gatto.Roles.Agents;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli.Launch;

//the role, endpoint, model and composition resolved for a launch or a /role switch, plus the memory index lines its budget dropped
internal sealed record RoleResolution(
    RoleFile Role, Model? Model, EndpointConfig Endpoint, string EndpointName, string ModelString, Composition Comp,
    int MemoryTruncatedLines, SkillSet Skills)
{
    //the facts the index of this resolution lists
    public int MemoryShownLines { get; init; }
}

//one launch's role, model and thinking with the switches that move them, so /role, /model and /effort read what the last switch wrote
internal sealed class LaunchState(
    ParsedArgs args, GattoConfig config, string home, string cwd, string rolesDir, string modelsDir,
    IReadOnlyDictionary<string, EndpointConfig> endpoints, string? launchEndpoint, string? sessionModel, WarningSink warn,
    bool memoryOn, List<(string Extension, string Line)> policyLines, GlyphSet glyphs,
    bool bare = false,   //true composes what every session in this home carries, so no project's context files and no project's memory index
    Func<SessionIdentity?>? sessionOf = null,   //the store's live session, read when a composition runs, null for a prefix that belongs to no session
    ModelCatalogue? catalogue = null,   //the live list the launch read, which speaks for the endpoint it was read for alone
    string? catalogueFor = null,
    List<(string Extension, Func<ContextRequest, string?> Provider)>? contextProviders = null,   //filled at the extension commit, as policyLines is
    string? profile = null)   //the user's folder, which holds the other harness's skills and spells the home for the gate, the OS value when null
{
    internal readonly string Profile = profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    //a stale default is said once per process, since /role and the policy pass resolve again
    private readonly HashSet<string> _staleDefaultWarned = new(StringComparer.Ordinal);

    //the session's -m, which every switch moves, so ResolveRole reads it rather than the stale args.Model
    internal string? SessionModel = sessionModel;
    internal RoleFile Role = null!;
    internal Model? Model;
    internal EndpointConfig Endpoint = null!;
    internal string EndpointName = "";
    internal string ModelString = "";
    internal Composition Comp = null!;
    internal string LastComposedSystem = "";
    //the session every composition names last, read from the store after it changed, so a rotation that never committed names nothing it began
    private SessionIdentity? Session => sessionOf?.Invoke();
    private string? SessionId => Session?.IdText;
    internal BaselineSources LastComposedSources = null!;
    //the rows and parts of the last composition, which /new and /compact recompose without replacing Comp, so /skills and /context read these
    internal IReadOnlyList<SkillRow> LastListedSkills = [];
    internal IReadOnlyList<ContextPartText>? LastSystemParts;
    //the skills the last read found, the one set the list, /skills and the gate use, replaced only where a composition commits
    internal SkillSet Skills = SkillSet.Empty;
    internal string? LaunchBaseUrl;
    //the profile port of the model whose server of ours the launch reached, or the session's port on a server gatto does not run. a swap and a stop leave it
    internal int? LaunchHomePort;
    internal bool Cloud;
    internal int? ContextBudget;
    internal ReasoningHistory ReasoningHistory;
    //one bounded read of /props at launch, for the window, the vision bit and the thinking capability
    internal ServingProbe? LaunchServing;
    internal IReadOnlyDictionary<string, JsonElement?>? ReasoningMap;
    internal ThinkingLevel? BinaryOn;
    internal ThinkCapability ThinkCap;
    internal bool ThinkOn;
    //one sequence per composition this process makes, so every system message the session stores reads a higher number than the one before
    internal int BaselineSeq;
    internal IReadOnlyList<RoleFile> RoleFiles = [];
    //the one off flag of the session, seeded from gatto.json and read by the tools, the hooks and the commands
    internal readonly ArmedSources Armed = new(config.ExtensionsOff);
    internal ToolRegistry Tools => _tools ??= new ToolRegistry(Armed);
    private ToolRegistry? _tools;

    //the services the switches call, null until UseServices
    private AgentLoop _loop = null!;
    private RunAgentTool _runAgent = null!;
    private CitationGate _citationGate = null!;
    private HttpClient _probeHttp = null!;
    private TimeSpan _probeDeadline;
    private IUserPrompter? _prompter;
    private Theme? _launchTheme;

    internal void UseServices(
        AgentLoop loop, RunAgentTool runAgent, CitationGate citationGate, HttpClient probeHttp, TimeSpan probeDeadline,
        IUserPrompter? prompter, Theme? launchTheme)
    {
        _loop = loop;
        _runAgent = runAgent;
        _citationGate = citationGate;
        _probeHttp = probeHttp;
        _probeDeadline = probeDeadline;
        _prompter = prompter;
        _launchTheme = launchTheme;
    }

    //the time every role resolution spent reading context files with the skills beside them and the memory index, which the launch span reads once
    internal long ContextFilesTicks;
    internal long MemoryTicks;

    //the memory budget is the profile override, else gatto.json, else derived from the context window and clamped
    internal int MemoryBudget(Model? p) => MemoryBudget(p, EndpointName, Endpoint, ModelString);

    //the same budget for a resolution not yet adopted, whose endpoint and model the session does not hold
    private int MemoryBudget(Model? p, string endpointName, EndpointConfig ep, string modelString) =>
        p?.Profile.MemoryIndexBudget
        ?? config.MemoryIndexBudget
        ?? GattoApp.DerivedMemoryBudget(WindowFor(p, endpointName, ep, modelString));

    //the window a budget is cut from: a local model's own, and on any other endpoint the live entry's, else the endpoint's, else a folder of the model's name
    internal static int? BudgetWindow(Model? p, bool local, int? entryWindow, int? endpointContext) =>
        local ? p?.Profile.Context : entryWindow ?? endpointContext ?? p?.Profile.Context;

    private int? WindowFor(Model? p, string endpointName, EndpointConfig? ep, string modelString) =>
        BudgetWindow(p, endpointName == "local", EntryFor(endpointName, modelString)?.DefaultWindow is int w and > 0 ? w : null, ep?.Context);

    //the shared load, with the model passed in so a caller composes against the model armed at call time
    internal MemoryIndex.LoadResult LoadMemory(Model? p) => LoadMemory(p, EndpointName, Endpoint, ModelString);

    private MemoryIndex.LoadResult LoadMemory(Model? p, string endpointName, EndpointConfig ep, string modelString) => memoryOn && !bare
        ? MemoryIndex.Compose(MemoryDir.FindProjectRoot(cwd), MemoryBudget(p, endpointName, ep, modelString))
        : new MemoryIndex.LoadResult(null, 0);

    //the list's budget, 2 percent of the model's window clamped as the memory index is, the floor when the window is unknown
    internal static int SkillsBudget(Model? p) => GattoApp.DerivedMemoryBudget(p?.Profile.Context);

    //the skills read beside the context files. bare holds the home's alone, read under the home's own compat key
    private SkillSet ReadSkills(bool compatAtCwd)
    {
        var set = SkillDiscovery.Read(home, Profile, cwd, bare ? config.ContextCompat : compatAtCwd, parents: !bare && config.SkillsParents);
        return bare ? new SkillSet([.. set.Skills.Where(s => s.Place is SkillPlace.Home or SkillPlace.ClaudeHome)],
            [.. set.NotSkills.Where(n => n.Place is SkillPlace.Home or SkillPlace.ClaudeHome)]) : set;
    }

    //the rows a composition takes for a model, none when the list is off
    private (IReadOnlyList<SkillRow>? Rows, int LeftOut) CutSkills(SkillSet set, Model? p) => CutSkills(set, p, EndpointName, Endpoint, ModelString);

    private (IReadOnlyList<SkillRow>? Rows, int LeftOut) CutSkills(SkillSet set, Model? p, string endpointName, EndpointConfig ep, string modelString) =>
        config.SkillsList ? SkillList.Cut(set.Skills, GattoApp.DerivedMemoryBudget(WindowFor(p, endpointName, ep, modelString))) : (null, 0);

    //the one place a committed composition lands, so the prompt, its sources, the rows /skills reads and the held set name the same read
    internal void Commit(Composition comp, SkillSet skills)
    {
        Comp = comp;
        Recorded(comp, skills);
    }

    private void Recorded(Composition comp, SkillSet skills)
    {
        LastComposedSystem = comp.SystemText;
        LastComposedSources = comp.Sources;
        LastListedSkills = comp.ListedSkills;
        LastSystemParts = comp.SystemParts;
        Skills = skills;
    }

    //the owner of the endpoint a site resolves, asked per endpoint since a child or a picker may read another endpoint than the session's
    internal string? OwnerOf(string endpoint) => endpoints.TryGetValue(endpoint, out var ep) ? ep.Owner : null;

    //the endpoints a source registered at this launch, none for a source that was off, failed or came later
    internal IReadOnlyList<string> EndpointsOf(string source) =>
        [.. endpoints.Where(e => string.Equals(e.Value.Owner, source, StringComparison.OrdinalIgnoreCase)).Select(e => e.Key)];

    internal ModelCatalogue? Catalogue => catalogue;

    internal string? CatalogueFor => catalogueFor;

    //the names /model offers and a launch resolves against: the live list on the endpoint it was read for, else the declared one
    internal IReadOnlyList<string>? Listed => ListedFor(EndpointName, Endpoint);

    private IReadOnlyList<string>? ListedFor(string endpointName, EndpointConfig ep) =>
        catalogue is not null && catalogueFor == endpointName ? catalogue.Ids : ep.Models;

    //the live entry of a model on the session's endpoint, null when no list was read for it, so a /role onto another endpoint inherits nothing
    internal ModelEntry? EntryOf(string id) => EntryFor(EndpointName, id);

    private ModelEntry? EntryFor(string endpointName, string id) => catalogueFor == endpointName ? catalogue?.EntryOf(id) : null;

    //the entry's default level, which comes after a saved one, and a name no level parses to offers nothing
    private ThinkingLevel? EntryEffort(string endpointName, string id)
    {
        if (EntryFor(endpointName, id)?.DefaultEffort is not { } name) return null;
        try { return Thinking.Parse(name); }
        catch (GattoConfigException) { return null; }
    }

    //the entry's own window when it names a usable one
    internal int? EntryWindow(string id) => EntryOf(id)?.DefaultWindow is int w and > 0 ? w : null;

    //the levels the entry offers that the endpoint's map can send, empty when the entry names none or none of them parse
    private IReadOnlyList<ThinkingLevel> EntryLevels(string endpointName, string id)
    {
        if (EntryFor(endpointName, id)?.Efforts is not { Count: > 0 } names) return [];
        var levels = new List<ThinkingLevel>();
        foreach (var name in names)
        {
            try { levels.Add(Thinking.Parse(name)); }
            catch (GattoConfigException) { }   //a level core does not know is dropped from the offer, never a refusal of the launch
        }
        return levels;
    }

    //where a refusal sends the user to save a default: the contributing extension's companion file, else gatto.json
    private string DefaultsFile(string endpoint) =>
        OwnerOf(endpoint) is { } owner ? Path.Combine("extensions", owner + ".json") : "gatto.json";

    //a non-local session's saved level, parsed here since Core holds only the name, and a bad name is a config error naming its key
    internal static ThinkingLevel? SavedCloudEffort(GattoConfig? cfg, string home, string onEndpoint, string? owner, string modelId)
    {
        if (CompanionDefaults.Effort(home, cfg, onEndpoint, owner, modelId) is not { } levelName) return null;
        try { return Thinking.Parse(levelName); }
        catch (GattoConfigException ex)
        {
            var where = owner is null ? "gatto.json" : Path.Combine("extensions", owner + ".json");
            throw new GattoConfigException($"{where} defaults.{onEndpoint}.effort.{modelId}: {ex.Message}");
        }
    }

    //one resolution of role, endpoint, model and composition, run at launch and by /role, which fails before any client is built
    internal RoleResolution ResolveRole(string roleArg, IReadOnlyList<RoleFile>? roles = null)
    {
        //the seat with no role is built in code, so the folder is not read for it
        if (RoleFile.IsDefault(roleArg)) return ResolveLoaded(RoleFile.Default, roles, child: false);
        var available = RoleFile.ListNames(rolesDir);
        if (!available.Contains(roleArg, StringComparer.OrdinalIgnoreCase))
            throw new GattoConfigException($"unknown role '{roleArg}'. Available roles: {string.Join(", ", available.Prepend(RoleFile.DefaultName))}");
        //the role name takes the on-disk casing here, since the checks below are ordinal and gatto ORACLE must report oracle
        roleArg = available.First(n => string.Equals(n, roleArg, StringComparison.OrdinalIgnoreCase));
        return ResolveLoaded(RoleFile.Load(rolesDir, roleArg), roles, child: false);
    }

    //an off script never ran, so gatto cannot know which endpoint it would have named, and the clause names where the user looks
    private string OffClause() => config.ExtensionsOff is { Count: > 0 } off
        ? $"; extensions off: {string.Join(", ", off.Order(StringComparer.Ordinal))}" : "";

    //the -e endpoint first, so a /role with no endpoint of its own keeps the launch one, and the launch asks this before the state exists
    internal static string EndpointNameFor(string? launchEndpoint, RoleFile role, GattoConfig config) =>
        launchEndpoint ?? role.Endpoint ?? config.DefaultEndpoint;

    //the resolution of a role already in hand, so run_agent can check a merged role that was never a file. roles is the list a launch or a /role is about to hold, else the one held
    private RoleResolution ResolveLoaded(RoleFile role, IReadOnlyList<RoleFile>? roles, bool child)
    {
        //the --effort flag wins over the role's own thinking, like -e wins over its endpoint
        if (args.Effort is { } flagEffort) role = role with { ThinkingRequested = flagEffort };

        var endpointName = EndpointNameFor(launchEndpoint, role, config);
        if (!endpoints.TryGetValue(endpointName, out var ep))
            throw new GattoConfigException(args.Endpoint is not null
                ? $"-e names endpoint '{endpointName}', which is not defined in gatto.json. Endpoints: {string.Join(", ", endpoints.Keys.OrderBy(k => k, StringComparer.Ordinal))}{OffClause()}"
                : role.Endpoint is not null
                    ? $"role '{role.Name}' targets endpoint '{endpointName}', which is not defined in gatto.json"
                    : LaunchModel.MissingDefaultEndpoint(endpointName));

        //the endpoint's thinking-map keys are parsed here, so a bad key fails the launch with the endpoint named
        if (ep.Thinking is not null)
            foreach (var key in ep.Thinking.Keys)
            {
                try { Thinking.Parse(key); }
                catch (GattoConfigException ex)
                {
                    throw new GattoConfigException($"endpoint '{endpointName}' thinking map: {ex.Message}");
                }
            }

        var endpointIsLocal = endpointName == "local";

        //the model is resolved first, -m over the role file over the endpoint's saved model, so a shipped role with no model of its own still launches
        Model? model = null;
        EndpointConfig endpoint;
        string modelString;
        if (endpointIsLocal)
        {
            //a local endpoint takes -m as a model id
            var effectiveModel = RoleFile.EffectiveModel(role, SessionModel, config.ModelDefaultFor("local"));
            if (effectiveModel is null)
                throw new GattoConfigException(
                    $"role '{role.Name}' has no model for local endpoint '{endpointName}'. Set one via " +
                    "-m <model>, \"model\" in the role file, or defaults.local.model in gatto.json (see: gatto doctor)");

            role = role with { Model = effectiveModel };

            model = Model.Load(modelsDir, effectiveModel);
            modelString = model.Id;
            //the model holds the api key and the endpoint's client sends it, so it goes on the EndpointConfig, untouched when there is none
            var resolved = model.Profile.ApiKey is { Length: > 0 } modelApiKey
                ? ep with { ApiKey = modelApiKey }
                : ep;
            endpoint = resolved with { BaseUrl = LocalAddress(model, resolved.BaseUrl) };   //never null, so no local model reaches the client's fail-closed backstop
        }
        else
        {
            //the -m flag is a verbatim model string on a cloud endpoint. a listed endpoint hears the role only when the role was written for it, an unlisted one as before
            var offered = ListedFor(endpointName, ep);
            var explicitModel = offered is { Count: > 0 }
                ? SessionModel ?? (role.Endpoint == endpointName ? role.Model : null)
                : SessionModel ?? role.Model;
            var choice = LaunchModel.Resolve(endpointName, offered, explicitModel, CompanionDefaults.Model(home, config, endpointName, OwnerOf(endpointName)));
            if (choice.Warning is { } stale && _staleDefaultWarned.Add(stale)) warn.Warn(stale);
            var effectiveModel = choice.Model;
            if (offered is { Count: > 0 } listed && !listed.Contains(effectiveModel, StringComparer.Ordinal))
                throw new GattoConfigException(
                    $"endpoint '{endpointName}' has no model '{effectiveModel}'. Models: {string.Join(", ", listed)}");
            if (effectiveModel is null)
                throw new GattoConfigException(
                    $"role '{role.Name}' has no model for cloud endpoint '{endpointName}'. Set one via " +
                    $"-m <model>, \"model\" in the role file, or defaults.{endpointName}.model in {DefaultsFile(endpointName)} (see: gatto doctor)");

            role = role with { Model = effectiveModel };

            modelString = effectiveModel;
            //a folder of this name supplies its model parts here too, the serving, the port and the api key stay the endpoint's
            model = Model.TryLoad(modelsDir, effectiveModel);
            endpoint = ep;   //config requires an explicit base_url on a cloud endpoint
        }

        var readFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        var homeFile = config.ContextHome ? Path.GetFullPath(Path.Combine(home, "GATTO.md")) : null;
        var contextFiles = ContextFiles.Collect(cwd, config.ContextCompat, homeFile, out var compatAtCwd);
        //bare keeps the home's own file, which every session here carries, and drops each project's
        if (bare) contextFiles = [.. contextFiles.Where(f => string.Equals(f.Path, homeFile, StringComparison.OrdinalIgnoreCase))];
        var skills = ReadSkills(compatAtCwd);
        var memoryFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        ContextFilesTicks += memoryFrom - readFrom;
        //reloaded beside the context files at launch and on every /role, so the memory budget follows the model the role resolves to
        var memory = LoadMemory(model, endpointName, endpoint, modelString);
        MemoryTicks += System.Diagnostics.Stopwatch.GetTimestamp() - memoryFrom;
        var cut = CutSkills(skills, model, endpointName, endpoint, modelString);
        var comp = RoleComposition.Compose(role, model, contextFiles, endpoint.Thinking, modelString, OsWords.Name(), SessionId, cwd: cwd, guideLine: GuideFor(role, roles ?? RoleFiles), date: DateTime.Now,
            memoryIndex: memory.Text, memoryTruncatedLines: memory.TruncatedLines,
            skills: cut.Rows, skillsLeftOut: cut.LeftOut,
            policyLines: PolicyFor(role),
            savedEffort: endpointIsLocal ? null
                : SavedOffered(endpointName, modelString, SavedCloudEffort(config, home, endpointName, OwnerOf(endpointName), modelString), model?.Profile.Thinking ?? endpoint.Thinking)
                  ?? EntryEffort(endpointName, modelString),
            contextBlocks: child ? null : BlocksFor(Session, role.Name, modelString));   //a child's prompt carries no block, so no provider is called for one

        return new RoleResolution(role, model, endpoint, endpointName, modelString, comp, memory.TruncatedLines, skills) { MemoryShownLines = memory.ShownLines };
    }

    //the role files run_agent may call and what is wrong with each one that fails to load, since a broken file is never a dead launch. nothing is said or kept here
    internal (IReadOnlyList<RoleFile> Files, IReadOnlyList<string> Broken) ReadRoleFiles(string? warned = null)
    {
        var (loaded, broken) = (new List<RoleFile>(), new List<string>());
        foreach (var name in RoleFile.ListNames(rolesDir))
        {
            try { loaded.Add(RoleFile.Load(rolesDir, name)); }
            catch (GattoConfigException ex)
            {
                if (!string.Equals(name, warned, StringComparison.OrdinalIgnoreCase)) broken.Add(ex.Message);
            }
        }
        return (loaded, broken);
    }

    //the role files of a launch or a switch that goes through, with one warning for each broken one
    internal void HoldRoleFiles((IReadOnlyList<RoleFile> Files, IReadOnlyList<string> Broken) read)
    {
        RoleFiles = read.Files;
        foreach (var message in read.Broken) warn.Warn(message);
    }

    //the line that sends a question on gatto to its guide. null when the seat could not follow it: it lacks one of the two tools, or no role here is the guide that reads the manual
    internal string? GuideFor(RoleFile seat, IReadOnlyList<RoleFile> roles)
    {
        if (seat.Tools is { } held && !(held.Contains("run_agent") && held.Contains("read_file"))) return null;
        return roles.Any(r => r.Name == GuidePages.Name && r.Callable && r.Append?.Replace('/', '\\').Contains(@"guide\index.md", StringComparison.Ordinal) == true)
            ? RoleComposition.GuideLine(Path.Combine(GattoHome.Spelled(home), GuidePages.Name, "write-an-extension.md"))
            : null;
    }

    //gatto starts, probes, sizes and stops only the server of the endpoint named local, a model folder found on another endpoint supplies its model parts alone
    internal bool ServedHere() => EndpointName == "local";

    //where a local model is: its live record, else the session's address when its profile names the session's port or home port, else base_url, else its profile
    internal string LocalAddress(Model model, string? baseUrl)
    {
        var sessionPort = ServedHere() ? ServeCommand.PortOf(LaunchBaseUrl) : null;
        //a port the session or base_url already names keeps that spelling, so the address compares equal as a string
        string At(int port) =>
            port == sessionPort ? LaunchBaseUrl!
            : ServeCommand.PortOf(baseUrl) == port ? baseUrl!
            : $"http://127.0.0.1:{port}";
        if (GattoApp.ManagerFor(home, ServeCommand.ServerBinaryFor(model, config)).Running(model.Id) is { } up) return At(up.Port);
        //a model that is down and would serve where this session's model was to serve swaps there, never moved
        if (sessionPort is not null && (model.Profile.Port == LaunchHomePort || model.Profile.Port == sessionPort)) return LaunchBaseUrl!;
        return baseUrl ?? At(model.Profile.Port);
    }

    //whether the role file names a model of its own, read before a resolution writes the effective one into it
    internal bool RoleNamesModel(string roleArg)
    {
        if (RoleFile.IsDefault(roleArg)) return false;
        try { return RoleFile.Load(rolesDir, roleArg).Model is not null; }
        catch (GattoConfigException) { return false; }
    }

    //a role's tools key is the seat's whole list, so the loop and /tools read the one registry and the manifest keeps its order
    internal void ArmSeatTools(RoleFile r) => Tools.Allow(r.Tools);

    //the role being composed and not the registry's list, since /role composes before it commits. an extension with no tool keeps its line in every seat
    internal IReadOnlyList<(string Extension, string Line)> PolicyFor(RoleFile r) => r.Tools is not { } listed
        ? policyLines
        : [.. policyLines.Where(p => Tools.NamesFrom(p.Extension) is var names && (names.Count == 0 || names.Any(listed.Contains)))];

    //each provider's last failure, so one that fails the same way at every composition is said once
    private readonly Dictionary<string, string> _contextFailed = new(StringComparer.Ordinal);

    //each armed extension's block for one composition, none for a prefix that belongs to no session. a provider that throws gives no block, and a row when its failure is new
    private IReadOnlyList<(string Extension, string Text)> BlocksFor(SessionIdentity? session, string roleName, string modelString)
    {
        if (bare || session is null || contextProviders is not { Count: > 0 }) return [];
        var request = new ContextRequest(cwd, new SessionSeat(session.Id, session.Start, SeatName.Of(modelString, roleName)));
        var blocks = new List<(string Extension, string Text)>();
        foreach (var (name, provider) in contextProviders)
        {
            if (!Armed.IsOn(name)) continue;
            try
            {
                var text = provider(request);
                _contextFailed.Remove(name);
                if (text is not null) blocks.Add((name, text));
            }
            catch (Exception ex)
            {
                if (_contextFailed.TryGetValue(name, out var said) && said == ex.Message) continue;
                _contextFailed[name] = ex.Message;
                warn.Warn($"extension: {name} context: {ex.Message}");
            }
        }
        return blocks;
    }

    //the launch's sources for a replay's compare. the block of a provider that failed is kept as the model last saw it, since nothing is known of it and the stored prefix still holds it
    internal BaselineSources SourcesForReplay(BaselineSources effective)
    {
        var kept = (effective.Blocks ?? []).Where(b => _contextFailed.ContainsKey(b.Extension)).ToList();
        if (kept.Count == 0) return Comp.Sources;
        return Comp.Sources with { Blocks = [.. (Comp.Sources.Blocks ?? []).Concat(kept).OrderBy(b => b.Extension, StringComparer.Ordinal)] };
    }

    //read once the registry is complete, so a listed name that reads as not armed is one this session never offers
    internal void WarnSeatTools()
    {
        if (Role.Tools is not { } listed) return;
        var armed = Tools.Specs().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in listed)
            if (!armed.Contains(name)) warn.Warn($"role '{Role.Name}' lists {name}, which is not armed this session");
        //the one row that tells an empty list from no key, two edits apart in a file written by hand
        warn.Warn($"role '{Role.Name}' arms {Plural.Of(armed.Count, "tool")}");
    }

    //a role whose file tools are held to a folder still has a shell that writes anywhere, so it says so. a role with no tools key holds the shell too
    internal void WarnWriteDirShell()
    {
        if (Role.WriteDir is not null && Tools.Specs().Any(s => s.Name == "shell"))
            warn.Warn($"role '{Role.Name}': shell is not limited by write_dir");
    }

    //a delegate to the Repl, so it never references Gatto.Roles, and it reads the model and base URL a /model switch left
    internal ServingProbe ProbeServing()
    {
        if (LaunchBaseUrl is null || Cloud) return new ServingProbe(null);
        //a session gatto does not serve reads only the server's vision bit, since there is no served model to compare
        if (!ServedHere() || Model is null)
        {
            var connectLoaded = ServeProbe.ProbeAsync(_probeHttp, LaunchBaseUrl, CancellationToken.None, Endpoint.ApiKey, _probeDeadline)
                .GetAwaiter().GetResult();
            return new ServingProbe(connectLoaded?.NCtx, ThinkCapability.None, connectLoaded?.Vision);   //an unanswered probe leaves Vision null, which is unknown, so the refusal on false lets the attach go
        }
        var loaded = ServeProbe.ProbeAsync(_probeHttp, LaunchBaseUrl, CancellationToken.None, Endpoint.ApiKey, _probeDeadline)
            .GetAwaiter().GetResult();
        return new ServingProbe(loaded?.NCtx, loaded?.Capability ?? ThinkCapability.None, loaded?.Vision);
    }

    //the launch's resolution for the model the server holds, by the route a by-name /model takes, or null with nothing moved when it resolves to another address
    internal RoleResolution? ResolveServed(string roleName, string servedId)
    {
        var previous = SessionModel;
        SessionModel = servedId;
        RoleResolution res;
        try { res = ResolveRole(roleName); }
        catch (GattoConfigException) { SessionModel = previous; return null; }
        //a model whose profile names another port would send every request where no server answered
        if (!string.Equals(res.Endpoint.BaseUrl, LaunchBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            SessionModel = previous;
            return null;
        }
        return res;
    }

    internal static ThinkingMark ThinkingOf(Composition c) => new(c.Thinking.ToString().ToLowerInvariant(), c.ThinkingBody?.GetRawText());

    //the thinking is the one in force, which the effort switch and the toggle move away from what a fresh composition picks
    internal SessionBaseline NextBaseline(BaselineSources sources) => new(++BaselineSeq, Role.Name, ModelString,
        ReasoningHistory == ReasoningHistory.None ? "none" : "all", ThinkingOf(Comp), BaselineMarks.ToolsOf(Tools.Specs()), sources, EndpointName);

    //a Toggle model stores its choice in the same ModelDefaultEffort slot, on as the map's on-level and off as None
    internal bool DefaultThinkOn(Model? m) =>
        m?.Profile.DefaultEffort is { } persisted ? persisted != ThinkingLevel.None : config.Think != false;

    //the seam /effort, /role and /model drive: map bodies when there is a map, the generic enable_thinking kwarg otherwise
    internal (JsonElement? Body, string? Suffix) ToggleEntry(bool on) => BinaryOn is { } onLevel
        ? Gatto.Roles.Models.Thinking.ToggleBody(ReasoningMap, onLevel, on)   //map bodies, and ToggleBody guards an empty on-body
        : (ThinkCapabilitySniff.EnableThinkingBody(on), null);

    internal string ApplyToggle(bool on)
    {
        var (body, suffix) = ToggleEntry(on);
        Comp = Comp with { ThinkingBody = body, ThinkingSuffix = suffix };
        _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
        return "thinking " + (on ? "on" : "off");
    }

    //the one source for the footer's thinking slot, so a rebuild cannot disagree with the model's real capability
    internal string? ThinkingFooterName() =>
        ThinkCap == ThinkCapability.Toggle
            ? "thinking " + (ThinkOn ? "on" : "off")
            : (Model?.Profile.Thinking ?? Endpoint.Thinking) is null ? null : EffortSwitch.Name(Comp.Thinking);

    //unavailable only when ThinkCap is None or AlwaysOn and no map is configured (a degenerate map can still offer a level)
    internal bool ThinkingUnavailable() =>
        ThinkCap is ThinkCapability.None or ThinkCapability.AlwaysOn
        && (Model?.Profile.Thinking ?? Endpoint.Thinking) is null;

    //re-walks the context files and the memory index on each call, so /new, /compact and auto-compaction see edits and no ordinary turn does
    internal ComposedSystem RecomposeSystem() => RecomposeSystem(Session);

    //the session the prompt names is an argument, so /new can compose with the identity it is about to start. nothing here remembers it
    internal ComposedSystem RecomposeSystem(SessionIdentity? session)
    {
        IReadOnlyList<(string Path, string Content)> contextFiles;
        bool compatAtCwd;
        try
        {
            //first, so a throw here leaves memory and the held skills untouched and the degrade cannot half-apply a write
            contextFiles = ContextFiles.Collect(
                cwd, config.ContextCompat, config.ContextHome ? Path.Combine(home, "GATTO.md") : null, out compatAtCwd);
        }
        catch (GattoConfigException ex)   //never throws: a bad .gatto.json warns and hands back the last prefix that composed, since /new is how an edit is picked up
        {
            warn.Warn($"context files not re-read: {ex.Message}");
            return new ComposedSystem(LastComposedSystem, NextBaseline(LastComposedSources));
        }
        var skills = ReadSkills(compatAtCwd);

        var memory = LoadMemory(Model);
        var cut = CutSkills(skills, Model);
        var composed = RoleComposition.Compose(
            Role, Model, contextFiles,
            Endpoint.Thinking, ModelString, OsWords.Name(), session?.IdText, cwd: cwd, guideLine: GuideFor(Role, RoleFiles), date: DateTime.Now,
            memoryIndex: memory.Text, memoryTruncatedLines: memory.TruncatedLines,
            skills: cut.Rows, skillsLeftOut: cut.LeftOut,
            policyLines: PolicyFor(Role),
            contextBlocks: BlocksFor(session, Role.Name, ModelString));
        //never Comp, which carries the effort and the toggle the user set, so a fresh composition here would record the role's default
        Recorded(composed, skills);
        return new ComposedSystem(LastComposedSystem, NextBaseline(composed.Sources)) { Aside = MemoryIndex.Aside(memory.ShownLines, memory.TruncatedLines) };
    }

    //the three variables a shell child reads, rewritten only where the launch arms or a switch commits, so a refused command moves nothing
    internal void AdoptEnvironment()
    {
        if (bare) return;   //a bare run writes nothing to the environment, its caller owns it
        Environment.SetEnvironmentVariable("GATTO_ENDPOINT", EndpointName);
        Environment.SetEnvironmentVariable("GATTO_MODEL", ModelString);
        Environment.SetEnvironmentVariable("GATTO_EFFORT", EffortSwitch.Name(Comp.Thinking));
    }

    //re-runs the launch precedence and moves the state in place, so RecomposeSystem sees the new role at the next /new
    internal RoleSwitchResult SwitchRole(string requestedName)
    {
        RoleResolution res;
        var files = ReadRoleFiles();   //read first, since the prompt says whether this home has a guide
        try { res = ResolveRole(requestedName, files.Files); }
        catch (GattoConfigException ex) { return new RoleSwitchResult(false, "", null, null, ex.Message); }

        if (!string.Equals(res.Endpoint.BaseUrl, LaunchBaseUrl, StringComparison.OrdinalIgnoreCase))   //the client's base URL is fixed at construction, so a role on another URL is refused or it would talk to the old server
            return new RoleSwitchResult(false, "", null, null,
                $"role '{res.Role.Name}' resolves to {res.Endpoint.BaseUrl ?? "(no base_url)"}, but this " +
                $"session is connected to {LaunchBaseUrl}. Restart gatto to switch to a different " +
                "endpoint or a model served on a different address");
        //the wire is fixed with the address, so the same address on the other wire is refused the same way
        if (res.Endpoint.Wire != Endpoint.Wire)
            return new RoleSwitchResult(false, "", null, null,
                $"role '{res.Role.Name}' resolves to endpoint '{res.EndpointName}', whose wire differs from this session's. Restart gatto to switch endpoints");

        //a pinned local base_url lets two models share one URL, and llama-server ignores the request's model field, so a different model is refused
        if (EndpointName == "local" &&
            !string.Equals(res.Model?.Id, Model?.Id, StringComparison.OrdinalIgnoreCase))
            return new RoleSwitchResult(false, "", null, null,
                res.Model is null   //a cloud endpoint whose base_url matches the pinned local one, refused with an endpoint message since no model can be named
                    ? $"role '{res.Role.Name}' targets endpoint '{res.EndpointName}', but this session is " +
                      $"serving local model '{Model!.Id}'. Restart gatto to switch endpoints"
                    : $"role '{res.Role.Name}' uses model '{res.Model.Id}', but this session is serving " +
                      $"'{Model!.Id}'. Restart gatto to switch models");

        Role = res.Role; Model = res.Model; Endpoint = res.Endpoint;
        _loop.TraceRole = Role.Name;   //the next turn span names the role this switch armed
        EndpointName = res.EndpointName; ModelString = res.ModelString;
        Commit(res.Comp, res.Skills);   //updated here, the degrade target must follow the newly armed role
        HoldRoleFiles(files);   //only on a switch that commits, since run_agent's description rides every request and a refused switch must move no prefix
        ArmSeatTools(Role);   //the manifest rides every request too, so only a committed switch may change it
        WarnSeatTools();
        WarnWriteDirShell();
        _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);

        //armed for the new role, the ledger has been recording upstream all along so a switch never starts blind
        _citationGate.Armed = Comp.Gates.Contains(CitationGate.Name);

        //recompose overwrote the toggle body, so re-apply the session's on/off choice after a /role
        if (ThinkCap == ThinkCapability.Toggle) ApplyToggle(ThinkOn);
        var switchedTint = Role.ParsedTint();
        _launchTheme?.SetRoleTint(Role.Name, switchedTint?.Dark ?? Theme.Accent, switchedTint?.Light);
        AdoptEnvironment();   //the switch committed, so shell children read the new role's endpoint, model and level
        return new RoleSwitchResult(true, Role.Name, ModelString, Comp.SystemText, null,
            ThinkingFooterName(), NextBaseline(Comp.Sources), switchedTint, Role.Avatar, Role.FirstMessage);
    }

    //arms a model and leaves the role's gates alone, the decision is in ModelSwitch.Decide and the side effects here only on success
    internal ModelSwitchResult SwitchModel(string requestedModel, bool confirmed)
    {
        //an endpoint that names its models has no server to swap, so the switch is the name the next request carries
        var route = ModelSwitch.RouteOf(ServedHere(), Listed is { Count: > 0 }, Cloud);
        if (route == SwitchRoute.ByName)
        {
            if (Listed is { Count: > 0 } offered && !offered.Contains(requestedModel, StringComparer.Ordinal))
                return new ModelSwitchResult(false, requestedModel, null, null,
                    $"endpoint {EndpointName} has no model '{requestedModel}'. Models: {string.Join(", ", offered)}", null, null);
            //re-resolved for the new name, so its folder's parts replace the old one's and a model with no folder drops them
            var previousSession = SessionModel;
            SessionModel = requestedModel;
            RoleResolution switched;
            try { switched = ResolveRole(Role.Name); }
            catch (GattoConfigException ex)
            {
                SessionModel = previousSession;
                return new ModelSwitchResult(false, requestedModel, null, null, ex.Message, null, null);
            }
            var systemBefore = LastComposedSystem;
            Role = switched.Role; Model = switched.Model; ModelString = switched.ModelString;
            Commit(switched.Comp, switched.Skills);
            _loop.TraceRole = Role.Name;   //a /model can swap the role too, so the next turn span follows it
            //re-derived for the new model by the launch's own expression, or a switch between shapes keeps the old map's toggle or levels
            ReasoningMap = Model?.Profile.Thinking ?? Endpoint.Thinking;
            BinaryOn = Gatto.Roles.Models.Thinking.BinaryOnLevel(ReasoningMap);
            ThinkCap = Gatto.Roles.Models.Thinking.CapabilityOf(ReasoningMap, LaunchServing?.Capability ?? ThinkCapability.None);
            if (ThinkCap == ThinkCapability.Toggle) { ThinkOn = DefaultThinkOn(Model); ApplyToggle(ThinkOn); }
            else
            {
                //the new model takes its own level as a launch would, never the one the previous model was on
                var switchedLevel = Role.ThinkingRequested ?? SavedOffered(EndpointName, requestedModel, SavedCloudEffortOrNull(requestedModel), ReasoningMap)
                    ?? EntryEffort(EndpointName, requestedModel) ?? Model?.Profile.DefaultEffort ?? ThinkingLevel.Medium;
                SetEffort(EffortSwitch.Name(switchedLevel), false);
            }
            _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
            //a live entry names its own window, and a model with none on a listed endpoint takes the endpoint's
            if (catalogue is not null && catalogueFor == EndpointName)
            {
                ContextBudget = EntryWindow(ModelString) ?? Endpoint.Context;
                _loop.UpdateContextBudget(ContextBudget);   //the loop and the children cut against the window the screen names
                _runAgent.UpdateContextBudget(ContextBudget);
            }
            //the system text changes only when a folder's parts came or went, else only the baseline moves so a later continue finds the model the session ended on
            AdoptEnvironment();   //the name-only switch committed, so shell children read the new model and its level
            return new ModelSwitchResult(true, requestedModel,
                string.Equals(systemBefore, Comp.SystemText, StringComparison.Ordinal) ? null : Comp.SystemText,
                ContextBudget, null, null,
                ThinkingFooterName(), ThinkCap == ThinkCapability.Toggle, ThinkingUnavailable(), NextBaseline(LastComposedSources));
        }

        //refused here as well as at the Repl's gate, so a remote endpoint never reaches the serving machinery below
        if (route == SwitchRoute.Refuse)
            return new ModelSwitchResult(false, requestedModel, null, null, UnmanagedSession.ModelUnavailable(LaunchBaseUrl), null, null);

        IReadOnlyList<(string Path, string Content)> contextFiles;
        bool compatAtCwd;
        //a malformed .gatto.json fails the switch and leaves the session as it was, nothing is armed yet
        try
        {
            contextFiles = ContextFiles.Collect(
                cwd, config.ContextCompat, config.ContextHome ? Path.Combine(home, "GATTO.md") : null, out compatAtCwd);
        }
        catch (GattoConfigException ex)
        {
            return new ModelSwitchResult(false, requestedModel, null, null, ex.Message, null, null);
        }
        var skills = ReadSkills(compatAtCwd);

        //captured before the swap, since model still names the outgoing one and the deed's confirm and failure message name it
        var outgoing = Model;
        var serveManager = GattoApp.ManagerFor(home, ServeCommand.ServerBinaryFor(outgoing, config));
        var sessionPort = ServeCommand.PortOf(LaunchBaseUrl);

        //the target's own record is read before the port guard, so a model up elsewhere is refused with the sentence that names its own port
        if (LoadedIdOrNull(modelsDir, requestedModel) is { } targetId && serveManager.Running(targetId) is { } up && up.Port != sessionPort)
            return new ModelSwitchResult(false, targetId, null, null,
                ServeNotice.ServedElsewhereFromSession(targetId, up.Port, LaunchBaseUrl), null, null);

        //the index and the list are cut against the model being switched to, so each is a delegate rather than a value read up front
        var localBaseUrl = endpoints.TryGetValue("local", out var localEp) ? localEp.BaseUrl : null;
        var outcome = ModelSwitch.Decide(
            modelsDir, home, requestedModel, Role, contextFiles, Endpoint.Thinking, LaunchBaseUrl, SessionId, GuideFor(Role, RoleFiles), cwd,
            loadMemory: LoadMemory, policyLines: PolicyFor(Role),
            cutSkills: config.SkillsList ? m => SkillList.Cut(skills.Skills, SkillsBudget(m)) : null,
            addressPort: m => ServeCommand.PortOf(LocalAddress(m, localBaseUrl)),
            contextBlocks: m => BlocksFor(Session, Role.Name, m.Id));
        if (!outcome.Success || outcome.Model is null || outcome.Composition is null)
            return new ModelSwitchResult(false, outcome.ModelId, outcome.SystemText, outcome.ContextBudget,
                outcome.Message, null, null);   //no probe on a failed switch, nothing changed


        //a delegate rather than the prompter, so the deed does not know which face answers (a driver can make it throw)
        Func<Gatto.Repl.Prompts.WizardAsk, string?>? deedAsk =
            _prompter is Gatto.Repl.Prompts.IWizardPrompter deedAsker
                ? a => GattoApp.Label(deedAsker.AskOne(a))
                : null;

        //one delegate, the starter is called twice (incoming and restore) and the restore path must stay fakeable
        var deed = new ModelSwitchDeed.Seams(
            Swap: (served, to) =>
            {
                var (back, cannotRestore) = ServeCommand.RestoreTarget(modelsDir, served);
                return ServeCommand.SwapServerAsync(serveManager, served, sessionPort, back, to, warn.Warn, glyphs, cannotRestore)
                    .GetAwaiter().GetResult();
            },
            Start: m => ServerStart.StartAndWaitAsync(serveManager, m, warn.Warn, CancellationToken.None, glyphs, onPort: sessionPort)
                .GetAwaiter().GetResult() == StartEnd.Started);

        if (ModelSwitchDeed.Run(outcome, outgoing, serveManager, sessionPort,   //the serving change, then the persist, then the arm, in that order
                deedAsk, confirmed, warn.Warn, deed) is { } settled)   //confirmed means the wizard's done step already asked, and it reaches only the deed's swap confirm
            return settled;

        Model = outcome.Model;
        Commit(outcome.Composition, skills);   //updated, the degrade target must follow the newly armed model
        ModelString = outcome.Model.Id;
        ContextBudget = outcome.Model.Profile.Context;
        ReasoningHistory = outcome.Model.Profile.ReasoningHistory;
        //the switch arms the session's model, so a later /role sees it instead of the launch-time -m
        SessionModel = outcome.Model.Id;

        _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
        _loop.UpdateContextBudget(ContextBudget);
        _loop.UpdateReasoningHistory(ReasoningHistory);
        _runAgent.UpdateContextBudget(ContextBudget);
        _runAgent.UpdateReasoningHistory(ReasoningHistory);

        //only after the switch is committed, a failed load or persist never reaches this line
        var loaded = ServeProbe.ProbeAsync(_probeHttp, LaunchBaseUrl!, CancellationToken.None, Endpoint.ApiKey, _probeDeadline)   //only after the persist succeeded, so a doomed switch spends no round trip
            .GetAwaiter().GetResult();
        var mismatch = ModelSwitch.DescribeProbe(outcome.Model, loaded, modelsDir);
        //the incoming model's server may split its context across slots too, the launch rule again
        if (loaded is not null && mismatch is null)
        {
            var window = ModelWindow.Resolve(outcome.Model.Profile.Context, loaded.NCtx);
            ContextBudget = window.Budget;
            _loop.UpdateContextBudget(ContextBudget);
            _runAgent.UpdateContextBudget(ContextBudget);
            if (window.Line is string windowLine) warn.Warn(windowLine);
        }

        //re-derived for the new model, or a switch between shapes would re-apply the old map's toggle body over the new one
        ReasoningMap = Model.Profile.Thinking ?? Endpoint.Thinking;
        BinaryOn = Gatto.Roles.Models.Thinking.BinaryOnLevel(ReasoningMap);
        //a failed probe leaves a model with no map inert, a model with a map is decided by the map either way
        ThinkCap = Gatto.Roles.Models.Thinking.CapabilityOf(ReasoningMap, loaded?.Capability ?? ThinkCapability.None);   //before the ApplyToggle below, and a map decides the capability whatever the server's template says
        //the incoming model's own persisted default decides what ThinkOn starts as
        if (ThinkCap == ThinkCapability.Toggle) { ThinkOn = DefaultThinkOn(Model); ApplyToggle(ThinkOn); }

        //adds a line on success, since outcome.Message is null there, and outgoing names the model the session was on
        AdoptEnvironment();   //the serving switch committed, so shell children read the new model and the level it armed
        return new ModelSwitchResult(true, outcome.ModelId, outcome.SystemText, ContextBudget,
            SwapConfirm.SwitchNotice(confirmed, outgoing?.Id, outcome.ModelId) ?? outcome.Message,
            loaded?.NCtx, ThinkingFooterName(), ThinkCap == ThinkCapability.Toggle,
            ThinkingUnavailable(), NextBaseline(Comp.Sources));
    }

    //the id as its folder spells it, so a record is matched by the name it was written under. null when it does not load, and the switch says why
    private static string? LoadedIdOrNull(string modelsDir, string requested)
    {
        try { return Model.Load(modelsDir, requested).Id; }
        catch (GattoConfigException) { return null; }
    }

    //read from disk on each open, since the launch snapshot would miss a default written this session or keep one whose write failed
    internal string? CurrentDefaultFor(string onEndpoint)
    {
        try { return CompanionDefaults.Model(home, null, onEndpoint, OwnerOf(onEndpoint)); }
        catch (GattoConfigException) { return null; }   //a config that will not parse marks no default, and the rows still list
    }

    //the rows come ready-made since Repl cannot enumerate models, the loaded mark from the probe and current from the armed model
    internal IReadOnlyList<PickerItem> ListModels()
    {
        //an endpoint that names its models lists those, with nothing to probe
        if (!ServedHere() && Listed is { Count: > 0 } offered)
            return ListedModelRows.Build(offered, ModelString, CurrentDefaultFor(EndpointName), RowLevels);

        var loaded = LaunchBaseUrl is null
            ? null
            : ServeProbe.ProbeAsync(_probeHttp, LaunchBaseUrl, CancellationToken.None, Endpoint.ApiKey, _probeDeadline)
                .GetAwaiter().GetResult();

        //read once per open, so no two rows can disagree about the default
        var currentDefault = CurrentDefaultFor("local");

        var rows = new List<PickerItem>();
        foreach (var id in Model.ListIds(modelsDir))
        {
            Model p;
            try { p = Model.Load(modelsDir, id); }
            catch (GattoConfigException) { continue; }   //a model that will not load is not offered

            var ctx = p.Profile.Context >= 1024
                ? (p.Profile.Context / 1024) + "k"
                : p.Profile.Context.ToString();
            var file = Path.GetFileNameWithoutExtension(p.Profile.ActivePath);
            var label = $"{id,-16} {ctx,6}   {file}";
            var isSession = string.Equals(id, Model?.Id, StringComparison.OrdinalIgnoreCase);
            //a map-less model's toggle is the server's sniff, known for the model in use alone
            var (levels, effort) = ModelLevels.For(p.Profile.Thinking, p.Profile.DefaultEffort,
                knownToggle: isSession && ThinkCap == ThinkCapability.Toggle, thinkOnByDefault: config.Think != false);

            rows.Add(new PickerItem(id, label,
                Marked: Model.MatchesLoaded(p, loaded) == true,   //only a known match marks the row, unknown stays unmarked
                Current: string.Equals(id, Model?.Id, StringComparison.OrdinalIgnoreCase),
                //read from disk, so a session that switched models shows the two marks on different rows
                Default: string.Equals(id, currentDefault, StringComparison.OrdinalIgnoreCase),
                Columns: [ctx, file], Levels: levels, DefaultEffort: effort));
        }
        return rows;
    }

    //a listed row's levels as /effort would offer them for that model, landing on the saved level, else the live entry's, else the map's medium
    private (IReadOnlyList<string>? Levels, string? Default) RowLevels(string id)
    {
        var saved = SavedOffered(EndpointName, id, SavedCloudEffortOrNull(id), Model?.Profile.Thinking ?? Endpoint.Thinking, warnStale: false);   //a picker opens without a notice
        var (levels, effort) = ModelLevels.For(Endpoint.Thinking, saved ?? EntryEffort(EndpointName, id),
            knownToggle: id == ModelString && ThinkCap == ThinkCapability.Toggle, thinkOnByDefault: config.Think != false);
        var names = OfferedLevels(id).Select(EffortSwitch.Name).ToList();
        if (levels is null || names.Count == 0) return (levels, effort);
        var kept = levels.Where(names.Contains).ToList();
        if (kept.Count == 0) return (levels, effort);
        return (kept, effort is not null && kept.Contains(effort) ? effort : kept[0]);
    }

    //read fresh, since a level saved this session must show, and a file that will not load saves nothing to read
    internal ThinkingLevel? SavedCloudEffortOrNull(string modelId)
    {
        try { return SavedCloudEffort(null, home, EndpointName, OwnerOf(EndpointName), modelId); }
        catch (GattoConfigException) { return null; }
    }

    //the level a picker marks as default, the local profile's or the endpoint entry's for the model in use
    internal ThinkingLevel? SavedEffortNow() => ServedHere() && Model is not null ? Model.Profile.DefaultEffort : SavedCloudEffortOrNull(ModelString);

    //the level goes into the local model's profile.json, or with no local model into the endpoint's entry under the model in use
    internal string PersistEffort(ThinkingLevel level)
    {
        try
        {
            if (ServedHere() && Model is not null)   //a folder used on another endpoint is never edited from there, its effort is saved per endpoint
            {
                ModelDefaultEffort.Set(modelsDir, Model.Id, level);
                Model = Model with { Profile = Model.Profile with { DefaultEffort = level } };   //so the picker's default mark does not lag the write
                return $", saved as {Model.Id}'s default";
            }
            CompanionDefaults.SetEffort(home, EndpointName, OwnerOf(EndpointName), ModelString, EffortSwitch.Name(level));
            return $", saved as {ModelString}'s default";
        }
        catch (GattoConfigException ex) { return $", not saved: {ex.Message}"; }
    }

    //d on /model writes the cursor row's own level, resolved through that model's map and never the session model's. null on success
    internal string? SetModelDefaultEffort(string id, string levelName)
    {
        try
        {
            if (!ServedHere() && Listed is { Count: > 0 })
            {
                CompanionDefaults.SetEffort(home, EndpointName, OwnerOf(EndpointName), id, EffortSwitch.Name(ModelLevels.Resolve(Endpoint.Thinking, levelName)));
                return null;
            }
            var target = Model.Load(modelsDir, id);
            var level = ModelLevels.Resolve(target.Profile.Thinking, levelName);
            ModelDefaultEffort.Set(modelsDir, id, level);
            if (Model is { } inUse && string.Equals(inUse.Id, id, StringComparison.OrdinalIgnoreCase))
                Model = inUse with { Profile = inUse.Profile with { DefaultEffort = level } };   //so the marks do not lag the write
            return null;
        }
        catch (GattoConfigException ex) { return ex.Message; }
    }

    //the entry every effort change calls, adopting the shell variables once the level has landed so a refused one moves nothing
    internal EffortResult SetEffort(string levelArg, bool persist)
    {
        var landed = ApplyEffortLevel(levelArg, persist);
        if (landed.Success) AdoptEnvironment();
        return landed;
    }

    //re-resolves the thinking entry at the clamped level and mutates comp, so the footer and recompose read it, and a /role resets it
    private EffortResult ApplyEffortLevel(string levelArg, bool persist)
    {
        try
        {
            if (ThinkingUnavailable())   //a model with no reasoning switch refuses, there is nothing to apply or save
                return new EffortResult(false, null, "this model doesn't support changing the reasoning mode.");

            if (ThinkCap == ThinkCapability.Toggle)
            {
                //a Toggle model takes any argument: none or off means off, anything else means on
                var (on, toggleName) = EffortSwitch.OnToggle(levelArg);
                ThinkOn = on;
                var toggleMessage = $"effort: {toggleName}";
                //the map's own on-level when there is a map, Max when there is none, and DefaultThinkOn only asks whether the level is None
                toggleMessage += persist
                    ? PersistEffort(on ? (BinaryOn ?? ThinkingLevel.Max) : ThinkingLevel.None)
                    : ", only for this session";
                var toggled = ApplyToggle(on);
                return new EffortResult(true, toggled, toggleMessage, ThinkingOf(Comp));
            }

            var (effective, name, message) = EffortSwitch.Resolve(levelArg);
            if (OfferedLevels(ModelString) is { Count: > 0 } offered && !offered.Contains(effective))
                return new EffortResult(false, null,
                    $"effort {name} is not offered by {ModelString}: {string.Join(", ", offered.Select(EffortSwitch.Name))}");
            var map = Model?.Profile.Thinking ?? Endpoint.Thinking;

            //nothing is ever sent with no map, so the level name stays null and the footer chip hidden
            if (map is null)
            {
                Comp = Comp with { Thinking = effective, ThinkingBody = null, ThinkingSuffix = null };
                _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
                return new EffortResult(true, null,
                    $"effort: {name}, display only: no thinking map configured", ThinkingOf(Comp));
            }

            //the line and the chip report the level the map actually resolves to, and a null result is display-only like no map
            var landed = Thinking.LandedLevel(map, effective);
            if (landed is null)
            {
                Comp = Comp with { Thinking = effective, ThinkingBody = null, ThinkingSuffix = null };
                _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
                return new EffortResult(true, null,
                    $"effort: {name}, display only: no thinking map entry at or below this level", ThinkingOf(Comp));
            }

            var (body, suffix) = Thinking.ResolveEntry(map, effective);
            var landedName = EffortSwitch.Name(landed.Value);
            Comp = Comp with { Thinking = landed.Value, ThinkingBody = body, ThinkingSuffix = suffix };
            _loop.UpdateOverrides(ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);

            //a level the map moved says so and names the level asked of the map, and one it left keeps the cap message
            var landedMessage = landed.Value == effective
                ? message
                : $"effort: {landedName}, requested {name}, the nearest level this model declares";   //when the cap and the map both move it, only the map's move is reported, and the chip still matches what was sent

            //persist the resolved level, the s key and a switch's own apply are the session-only ways
            landedMessage += persist ? PersistEffort(landed.Value) : ", only for this session";

            return new EffortResult(true, landedName, landedMessage, ThinkingOf(Comp));
        }
        catch (GattoConfigException ex) { return new EffortResult(false, null, ex.Message); }
    }

    //the entry's levels the map can send, empty when the entry narrows nothing, so a model off the live list offers the whole map
    private IReadOnlyList<ThinkingLevel> OfferedLevels(string id) => OfferedOn(EndpointName, id, Model?.Profile.Thinking ?? Endpoint.Thinking);

    private IReadOnlyList<ThinkingLevel> OfferedOn(string endpointName, string id, IReadOnlyDictionary<string, JsonElement?>? map)
    {
        if (map is null) return [];
        var keys = new HashSet<ThinkingLevel>();
        foreach (var key in map.Keys)
        {
            try { keys.Add(Thinking.Parse(key)); }
            catch (GattoConfigException) { }   //the launch already refused a bad key, nothing to offer from one here
        }
        return [.. EntryLevels(endpointName, id).Where(keys.Contains).Distinct().Order()];
    }

    //a saved level the live entry no longer offers falls to the entry's default, else its first offered level, warned once per process and never written
    private ThinkingLevel? SavedOffered(string endpointName, string id, ThinkingLevel? saved, IReadOnlyDictionary<string, JsonElement?>? map, bool warnStale = true)
    {
        if (saved is not { } level) return null;
        var offered = OfferedOn(endpointName, id, map);
        if (offered.Count == 0 || offered.Contains(level)) return level;
        var used = EntryEffort(endpointName, id) is { } d && offered.Contains(d) ? d : offered[0];
        var line = $"the saved effort '{EffortSwitch.Name(level)}' is no longer offered by '{id}'; using '{EffortSwitch.Name(used)}'";
        if (warnStale && _staleDefaultWarned.Add(line)) warn.Warn(line);
        return used;
    }

    //one row per level this model's map declares, or none and on for a Toggle, and empty when there is nothing to offer
    internal IReadOnlyList<PickerItem> ListEfforts()   //built fresh on each open, so a /model shows at the next /effort
    {
        if (ThinkCap == ThinkCapability.Toggle)
            return new List<PickerItem>
            {
                new("none", "none", Marked: !ThinkOn, Current: !ThinkOn,
                    Default: SavedEffortNow() == ThinkingLevel.None, Sentence: ModelLevels.NoneSentence),
                //any persisted level other than None means on was saved, a map-less model stores the Max sentinel
                new("on", "on", Marked: ThinkOn, Current: ThinkOn,
                    Default: SavedEffortNow() is { } d && d != ThinkingLevel.None, Sentence: ModelLevels.OnSentence),
            };

        //no map means no rows, and a degenerate map with a lone on-level still has rows to show
        if ((Model?.Profile.Thinking ?? Endpoint.Thinking) is not { } effortMap) return Array.Empty<PickerItem>();

        var savedLevel = SavedEffortNow();
        var offered = OfferedLevels(ModelString);
        return effortMap.Keys
            .Select(Thinking.Parse)
            .Where(l => offered.Count == 0 || offered.Contains(l))
            .OrderBy(l => l)
            .Select(l =>
            {
                var levelName = EffortSwitch.Name(l);
                var (body, suffix) = Thinking.ResolveEntry(effortMap, l);
                return new PickerItem(levelName, levelName,
                    Marked: l == Comp.Thinking, Current: l == Comp.Thinking,
                    Default: savedLevel == l, Sentence: ModelLevels.Sentence(body, suffix, glyphs));
            })
            .ToList();
    }

    //a replay keeps the thinking the session was sent with, through the effort switch so the loop, the footer and the children's GATTO_EFFORT agree
    internal void ResumeThinking(Conversation resumed, ThinkingMark stored)
    {
        var level = ThinkCap == ThinkCapability.Toggle
            ? (stored.BodyJson == ThinkingMark.CompactJson(ToggleEntry(true).Body?.GetRawText()) ? "on" : "none")
            : stored.Level;
        if (level is null) return;
        if (SetEffort(level, false).Thinking is { } applied) resumed.SetThinking(applied);
        AdoptEnvironment();   //a replay states its own thinking whatever the effort switch answered, so the write runs either way
    }

    //the model's own instructions as the composition holds them, for the note that says they changed
    internal string? ModelAppendText() => string.IsNullOrWhiteSpace(Model?.SystemAppend) ? null : Model.SystemAppend;

    //the checks /role makes, on the called role merged with the one this session runs, so the child never falls back
    internal string? RefuseRole(RoleFile called)
    {
        var merged = RoleMerge.ForChild(called, Role);
        //another endpoint is refused by name before its model resolves, since the merge hands it the caller's model and that refusal would name the wrong thing
        var wanted = launchEndpoint ?? merged.Endpoint ?? config.DefaultEndpoint;
        //a local model's address is judged after it resolves, since a live record can put it on another port than base_url
        if (endpoints.TryGetValue(wanted, out var wantedEp) && wantedEp.BaseUrl is not null
            && ((wanted != "local" && !string.Equals(wantedEp.BaseUrl, LaunchBaseUrl, StringComparison.OrdinalIgnoreCase)) || wantedEp.Wire != Endpoint.Wire))
            return $"role '{called.Name}' wants endpoint '{wanted}', this session is on '{EndpointName}'";
        RoleResolution res;
        try { res = ResolveLoaded(merged, null, child: true); }
        catch (GattoConfigException ex) { return ex.Message; }
        //the model first, since on local with no base_url each model has its own port and another model also differs in URL
        if (EndpointName == "local" && !string.Equals(res.Model?.Id, Model?.Id, StringComparison.OrdinalIgnoreCase))
            return $"role '{called.Name}' wants model '{res.ModelString}', this session serves '{ModelString}'";
        if (!string.Equals(res.Endpoint.BaseUrl, LaunchBaseUrl, StringComparison.OrdinalIgnoreCase) || res.Endpoint.Wire != Endpoint.Wire)
            return $"role '{called.Name}' wants endpoint '{res.EndpointName}', this session is on '{EndpointName}'";
        return null;
    }

    //what the seat holds now, which bounds every child it starts
    internal SeatBound Bound => new(Role.Tools, Role.WriteDir);

    //whether a run_agent call runs with nobody asked. true for a child that can only read, on this session's own endpoint and model. true too for a call that starts no child, which the tool refuses in its own words
    internal bool RunsUnasked(ToolCall call)
    {
        RoleFile called;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson.Length > 0 ? call.ArgumentsJson : "{}");
            called = RunAgentTool.Asked(doc.RootElement, RoleFiles).Role;
        }
        catch (JsonException) { return false; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }
        //what the child reads goes to the server that answers it, so another endpoint asks, and so does another model, since one endpoint can front several providers
        return EndpointNameFor(launchEndpoint, RoleMerge.ForChild(called, Role), config) == EndpointName
            && (called.Model is null || string.Equals(called.Model, ModelString, StringComparison.OrdinalIgnoreCase))
            && SubagentWiring.Held(called, Bound, SubagentWiring.Builtins()).All(PermissionGate.OnlyReads);
    }

    //a child is a fresh conversation, so the context files read at its call move no prefix the caller holds. no extension tool reaches it, so no policy line does
    internal (Composition Comp, string ModelString) ComposeChild(RoleFile called)
    {
        var merged = RoleMerge.ForChild(called, Role);
        if (args.Effort is { } flagEffort) merged = merged with { ThinkingRequested = flagEffort };
        var files = merged.ContextFiles
            ? ContextFiles.Collect(cwd, config.ContextCompat, config.ContextHome ? Path.Combine(home, "GATTO.md") : null)
            : Array.Empty<(string Path, string Content)>();
        if (called.Model is null)
            return (RoleComposition.Compose(merged, Model, files, Endpoint.Thinking, ModelString, OsWords.Name(), SessionId, cwd: cwd, guideLine: null, date: DateTime.Now,
                memoryIndex: null, skills: null, policyLines: null,
                savedEffort: EndpointName == "local" ? null
                    : SavedOffered(EndpointName, ModelString, SavedCloudEffort(config, home, EndpointName, OwnerOf(EndpointName), ModelString), Model?.Profile.Thinking ?? Endpoint.Thinking)), ModelString);
        //the refusal check resolved the same merged role before this runs, so a throw here is a file changed in between and the loop reports it
        var res = ResolveLoaded(called.ThinkingRequested is null ? merged with { ThinkingRequested = Comp.Thinking } : merged, null, child: true);   //another model with no level of its own takes the session's, and --effort still wins inside
        return (RoleComposition.Compose(res.Role, res.Model, files, res.Endpoint.Thinking, res.ModelString, OsWords.Name(), SessionId, cwd: cwd, guideLine: null, date: DateTime.Now,
            memoryIndex: null, skills: null, policyLines: null,
            savedEffort: res.EndpointName == "local" ? null : SavedCloudEffort(config, home, res.EndpointName, OwnerOf(res.EndpointName), res.ModelString)), res.ModelString);
    }

    //what every run_agent request carries, read at call time so a child follows the last switch
    internal (string Model, JsonElement? Sampling, JsonElement? Body, string? Suffix) RequestSettings() =>
        (ModelString, Comp.Sampling, Comp.ThinkingBody, Comp.ThinkingSuffix);
}
