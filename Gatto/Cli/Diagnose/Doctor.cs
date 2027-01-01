using System.Globalization;
using System.Text.Json;
using Gatto.Cli.Install;
using Gatto.Cli.Launch;
using Gatto.Cli.Setup;
using Gatto.Cli.Update;
using Gatto.Core;
using Gatto.Core.Acquire;
using Gatto.Core.Home;
using Gatto.Core.Memory;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Session;
using Gatto.Extensions;
using Gatto.Roles;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli.Diagnose;

//a row per check, and a failed row has its fix under it. one fault fails one row, and a row that waits on it says it was not checked
public sealed class Doctor(
    HttpClient http,
    Func<string, ProbeResult>? probeBinary = null,
    Func<IReadOnlyList<Gatto.Roles.Serve.RunningInfo>>? runningServers = null,
    Theme? theme = null,
    //the update fetch is injected like every outside-world seam here, null adds no line so the test suite stays hermetic
    Func<CancellationToken, Task<UpdateState?>>? checkUpdate = null,
    //the historical set behind the extensions check, a test injects it and production passes null
    IReadOnlySet<string>? shippedHistorical = null,
    //the columns a long row folds in, 0 folds nothing, so through a pipe each row is one line
    int width = 0)
{
    //only Failed makes the exit non-zero
    private enum Mark { Passed, Failed, Info, NotChecked }

    //a name for the column, the text beside it, and what goes under the text: the other problems, then the fix
    private sealed record Row(Mark Mark, string Name, string Text, params string[] Under);

    private static Row Passed(string name, string text) => new(Mark.Passed, name, text);
    private static Row Info(string name, string text) => new(Mark.Info, name, text);
    private static Row Failed(string name, string text, params string[] under) => new(Mark.Failed, name, text, under);
    private static Row Failed(string name, IReadOnlyList<string> problems, string fix) => new(Mark.Failed, name, problems[0], [.. problems.Skip(1), fix]);
    private static Row NotChecked(string name, string because) => new(Mark.NotChecked, name, "not checked, " + because);

    private const string NoConfig = "gatto.json failed to load";

    //the cells of the longest name, context files
    private const int NameWidth = 13;

    //each network check holds its own deadline, since the client carries none
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(5);

    private static CancellationTokenSource DeadlineFor(CancellationToken ct)
    {
        var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(ReadDeadline);
        return read;
    }

    public async Task<int> RunAsync(string home, string cwd, TextWriter output, CancellationToken ct)
    {
        var configPath = Path.Combine(home, "gatto.json");
        var modelsDir = Path.Combine(home, "models");
        var rolesDir = Path.Combine(home, "roles");
        var extensionsDir = Path.Combine(home, "extensions");

        GattoConfig? config = null;
        string? configError = null;
        try { config = GattoConfig.Load(home); }
        catch (GattoConfigException ex) { configError = ex.Message; }
        var project = FolderSettings.Read(cwd, home);

        var modelIds = Model.ListIds(modelsDir);
        var loadedModels = new Dictionary<string, (Model? Model, string? Error)>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in modelIds)
        {
            try { loadedModels[id] = (Model.Load(modelsDir, id), null); }
            catch (GattoConfigException ex) { loadedModels[id] = (null, ex.Message); }
        }

        //the glyph set is resolved once here and handed to every check that draws a mark, the same resolver the banner uses
        var g = CommandBanner.GlyphsFor(home);

        //the two folders are named once and before the checks run, so no passing row spells them
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        new CliSurface(output, theme, g).Row((CliSurface.Gutter + $"home {PathWords.Home(home, user)} {g.Dot} folder {PathWords.Home(cwd, user)}", CliInk.Dim));
        output.WriteLine();

        //read once, so the server check and the running rows describe the same servers
        var running = runningServers?.Invoke() ?? [];

        //the checks print in the numbered order, and config and models are resolved once above so the checks that need them never re-parse
        var results = new List<Row>
        {
            await CheckServerAsync(rolesDir, config, loadedModels, running, g, ct).ConfigureAwait(false),
        };

        if (config is not null) results.AddRange(await CheckEndpointsAsync(rolesDir, config, g, ct).ConfigureAwait(false));

        var conflicts = new List<string>();   //the roles check finds them, the companions row says them, since their fix is a companion file
        results.AddRange(new List<Row>
        {
            CheckConfig(config, configError, configPath),
            CheckModels(modelsDir, Gatto.Core.Acquire.ModelLocation.SuggestedDir(home, null), Gatto.Core.Acquire.ModelLocation.SuggestedDir(home, config?.WeightsRoot),
                modelIds, loadedModels, g),
            CheckRoles(rolesDir, home, config, g, conflicts),
            CheckExtensions(home, extensionsDir, g, shippedHistorical),
        });
        if (CheckCompanions(home, extensionsDir, conflicts) is { } companions) results.Add(companions);
        results.AddRange(CheckEngines(home, config, modelIds, loadedModels, g));
        results.AddRange(new List<Row>
        {
            CheckPermissions(home, cwd),
            CheckContextFiles(home, cwd, config, project, g),
            CheckProjectSettings(cwd, project),
            CheckMemory(cwd, config, project, g),
        });

        //info rows are appended after the checks so they stay grouped, a null producer contributes no row
        if (CheckDownloadsLocation(loadedModels, g) is { } dlLine) results.Add(dlLine);
        if (CheckAutoCompact(config, project, g) is { } acLine) results.Add(acLine);
        results.AddRange(CheckRunningServers(running, loadedModels, g));
        results.AddRange(CheckTintContrast(rolesDir));
        results.AddRange(CheckStores(home, cwd, g));
        //doctor checks for updates whatever update_check says, typing the command is the consent
        if (checkUpdate is not null)
            results.Add(await CheckUpdateAsync(checkUpdate, SelfInstall.IsInstalled(), ct).ConfigureAwait(false));

        foreach (var row in results) Print(output, row, g);

        return results.Any(r => r.Mark is Mark.Failed) ? 1 : 0;
    }

    //the mark, the name in its column and the text beside it. a fold and every line under the text start where the text does
    private void Print(TextWriter output, Row row, Gatto.Terminal.GlyphSet g)
    {
        var mark = row.Mark switch
        {
            Mark.Passed => Paint(g.Ok, Theme.Ok),
            Mark.Failed => Paint(g.Bad, Theme.Err),
            Mark.Info => Paint("i", Theme.Dim),
            _ => Paint(g.Dot, Theme.Dim),
        };
        var lead = $"{mark} {row.Name.PadRight(NameWidth)}  ";
        var hang = new string(' ', 2 + NameWidth + 2);
        foreach (var text in row.Under.Prepend(row.Text))
            foreach (var (_, line) in SetupRows.Wrap(PathWords.InText(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), width, glyphs: g, frameGutter: hang))
            {
                output.WriteLine(lead + line);
                lead = hang;
            }
    }

    //an info row even when the version is behind, that is not a fault of this machine. the budget is 1s for the whole exchange and 500ms to connect
    private static async Task<Row> CheckUpdateAsync(
        Func<CancellationToken, Task<UpdateState?>> fetch, bool installed, CancellationToken ct)
    {
        var state = await fetch(ct).ConfigureAwait(false);

        if (state is null)
            //quiet and true: gatto could not ask, and that is not a failure of the setup
            return Info("updates", "couldn't reach GitHub just now");

        return Info("updates", UpdateCheck.Line(state, Gatto.Core.GattoVersion.String, installed)
            ?? UpdateCheck.SilenceNote(state.Latest, Gatto.Core.GattoVersion.String));
    }

    //only the glyph is painted, a row reads best in the terminal's foreground. a null theme hands the text back plain, so a piped doctor stays clean
    private string Paint(string s, RgbColor color) => theme is null ? s : theme.Paint(s, color);

    //1. the default model's server, at its live record, else base_url, else its profile's port unless another server of ours holds that port
    private async Task<Row> CheckServerAsync(string rolesDir,
        GattoConfig? config, IReadOnlyDictionary<string, (Model? Model, string? Error)> loadedModels,
        IReadOnlyList<Gatto.Roles.Serve.RunningInfo> running, Gatto.Terminal.GlyphSet g, CancellationToken ct)
    {
        const string name = "server";
        if (config is null) return NotChecked(name, NoConfig);

        if (!config.Endpoints.TryGetValue("local", out var localEp))
            return Passed(name, $"skipped {g.Dot} no \"local\" endpoint configured (cloud-only setup)");

        //the local endpoint's own entry, since the default endpoint's model may belong to a cloud endpoint
        var localModel = config.ModelDefaultFor("local");
        var active = localModel is not null && loadedModels.TryGetValue(localModel, out var known) ? known.Model : null;
        var own = active is null ? null : running.FirstOrDefault(r => string.Equals(r.Model, active.Id, StringComparison.OrdinalIgnoreCase));

        string url;
        if (own is not null)
        {
            url = $"http://127.0.0.1:{own.Port}";
        }
        else if (localEp.BaseUrl is not null)
        {
            url = localEp.BaseUrl;
        }
        else if (NoModelYet(config))
        {
            //no address and no model to take a port from is a home before setup, so setup is the remedy and not a gatto.json edit
            return Failed(name, "no model is set up", "run: gatto setup");
        }
        else if (localModel is null)
        {
            //the starter's empty local entry beside a default elsewhere is a home that never set up a local model, so setup is not the remedy
            return Passed(name, $"skipped {g.Dot} no local model set up, the default endpoint is '{config.DefaultEndpoint}'");
        }
        else if (active is null)
        {
            //a profile that does not load fails the models row, and a name with no profile fails no row but this one
            return loadedModels.ContainsKey(localModel)
                ? NotChecked(name, $"model '{localModel}' failed to load")
                : Failed(name, $"model '{localModel}' failed to load (no such model)", $"run: gatto serve start {localModel} after fixing the model");
        }
        else if (running.Any(r => r.Port == active.Profile.Port))
        {
            //another model's server would answer the probe, and its health is not the default's
            return Stopped(active);
        }
        else
        {
            url = $"http://127.0.0.1:{active.Profile.Port}";
        }

        var start = $"run: gatto serve start {localModel ?? "<model>"}";
        using var read = DeadlineFor(ct);
        try
        {
            using var resp = await http.GetAsync(url.TrimEnd('/') + "/health", read.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? Passed(name, $"running at {url}")
                : Failed(name, $"{url} responded {(int)resp.StatusCode}", start);
        }
        //nothing listens where gatto would serve the model, the state between two sessions and no fault
        catch (HttpRequestException ex) when (active is not null && own is null && ex.HttpRequestError is HttpRequestError.ConnectionError)
        {
            return Stopped(active);
        }
        catch (Exception)
        {
            return Failed(name, $"{url} unreachable", start);
        }

        Row Stopped(Model model) => Info(name, $"not running {g.Dot} "
            + (ABareLaunchStarts(model, config, rolesDir) ? $"gatto starts {model.Id} by default" : $"gatto serve start {model.Id}"));
    }

    //a home before setup: the default endpoint is gatto's own, with no address and no model
    private static bool NoModelYet(GattoConfig config) =>
        config.DefaultEndpoint == "local" && config.ModelDefaultFor("local") is null
        && config.Endpoints.TryGetValue("local", out var local) && local.BaseUrl is null;

    //whether gatto typed alone starts this model: its profile does not say no, and the default role and endpoint lead to it
    private static bool ABareLaunchStarts(Model model, GattoConfig config, string rolesDir)
    {
        RoleFile? role;
        try { role = DefaultRole(config, rolesDir); }
        catch (GattoConfigException) { return false; }   //the launch refuses on this role, and the roles row says why
        return AutoServe.Decide(interactive: true,
                gattoServesThisEndpoint: (role?.Endpoint ?? config.DefaultEndpoint) == "local"
                    && string.Equals(role?.Model ?? model.Id, model.Id, StringComparison.OrdinalIgnoreCase),
                serverAnswered: false, model.Profile.AutoServe, canAsk: true) is AutoServeAction.Serve;
    }

    private static RoleFile? DefaultRole(GattoConfig config, string rolesDir) =>
        config.DefaultRole is { } named && !RoleFile.IsDefault(named) ? RoleFile.Load(rolesDir, named) : null;

    //the endpoint a launch talks to, the default role's own before gatto.json's
    private static string LaunchEndpoint(GattoConfig config, string rolesDir)
    {
        try { return DefaultRole(config, rolesDir)?.Endpoint ?? config.DefaultEndpoint; }
        catch (GattoConfigException) { return config.DefaultEndpoint; }
    }

    //1b. every endpoint but local that has a base_url answers /v1/models. the ones that do share a row, and one that does not has its own
    private async Task<IReadOnlyList<Row>> CheckEndpointsAsync(string rolesDir, GattoConfig config, Gatto.Terminal.GlyphSet g, CancellationToken ct)
    {
        var answers = new List<string>();
        var apart = new List<Row>();
        var needed = LaunchEndpoint(config, rolesDir);
        foreach (var (name, ep) in config.Endpoints)
        {
            if (name == "local" || ep.BaseUrl is null) continue;   //the server row speaks for local
            var (models, row) = await ReadEndpointAsync(name, ep, name == needed, g, ct).ConfigureAwait(false);
            if (row is not null) apart.Add(row);
            else answers.Add($"{name}, {Plural.Of(models, "model")}");
        }
        return answers.Count == 0 ? apart : [Passed("endpoints", string.Join($" {g.Dot} ", answers)), .. apart];
    }

    private async Task<(int Models, Row? Row)> ReadEndpointAsync(
        string name, Gatto.Core.Client.EndpointConfig ep, bool needed, Gatto.Terminal.GlyphSet g, CancellationToken ct)
    {
        var url = ep.BaseUrl!.TrimEnd('/') + "/v1/models";
        (int, Row?) Fault(string what, string fix) => (0, Failed("endpoint", $"{name} {g.Dot} {url} {what}", fix));
        using var read = DeadlineFor(ct);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            Gatto.Core.Client.EndpointAuth.Apply(req, ep);     //key_env'd endpoints must not 401 falsely
            using var resp = await http.SendAsync(req, read.Token).ConfigureAwait(false);

            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return Fault("rejected auth", "set key_env in gatto.json if this server needs a key, "
                    + "or check this is the right port (wrong port: something else may own it)");

            var body = await resp.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.ValueKind == System.Text.Json.JsonValueKind.Array)
                    return (data.GetArrayLength(), null);
            }
            catch (System.Text.Json.JsonException) { }
            return Fault($"answered but is not OpenAI-shaped {g.Dot} something else owns this port", "check the port in gatto.json");
        }
        //a server of the user's own on this machine is off, and a launch does not need it
        catch (HttpRequestException ex) when (!needed && new Uri(url).IsLoopback && ex.HttpRequestError is HttpRequestError.ConnectionError)
        {
            return (0, Info(name, "not running"));
        }
        catch (Exception)
        {
            return Fault($"unreachable {g.Dot} server not running / wrong port", "start your server");
        }
    }

    //info: the model file lives in Downloads. the folder and the containment rule come from ModelLocation, which the wizard's move offer asks too
    private static Row? CheckDownloadsLocation(
        IReadOnlyDictionary<string, (Model? Model, string? Error)> loadedModels, Gatto.Terminal.GlyphSet g)
    {
        var dl = Gatto.Core.Acquire.ModelLocation.DownloadsDir;
        foreach (var (id, (model, _)) in loadedModels)
            if (model is not null && Gatto.Core.Acquire.ModelLocation.IsInside(dl, model.Profile.ActivePath))
                return Info("downloads", $"model '{id}' is inside Downloads, "
                    + Gatto.Core.OsWords.Say("which Windows can be set to clean automatically", "which is easy to clean out by accident")
                    + $" {g.Dot} consider moving it and updating the model's files");
        return null;
    }

    //says so when the project's file sets auto-compaction, and stays silent when the home has it off too
    private static Row? CheckAutoCompact(GattoConfig? home, FolderSettings project, Gatto.Terminal.GlyphSet g)
    {
        if (home is null || project.Settings is not { } own || !own.Sets("auto_compact")) return null;
        return own.Over(home).AutoCompact is double at
            ? Info("auto-compact", $"{(int)Math.Round(at * 100)}%, set by the project")
            : home.AutoCompact is null ? null
            : Info("auto-compact", $"disabled by the project {g.Dot} long sessions will elide instead");
    }

    //info: one row per gatto-managed server running, in the records' order
    private static IEnumerable<Row> CheckRunningServers(IReadOnlyList<Gatto.Roles.Serve.RunningInfo> running,
        IReadOnlyDictionary<string, (Model? Model, string? Error)> loadedModels, Gatto.Terminal.GlyphSet g)
    {
        foreach (var run in running)
        {
            //the size is the whole model's, so sum the shard set rather than price the active file
            var size = "";
            if (loadedModels.TryGetValue(run.Model, out var p) && p.Model is not null
                && Gatto.Core.Acquire.ModelDiscovery.SetBytesOrNull(p.Model.Profile.ActivePath) is { } bytes)
                size = ", " + SizeWords.Gb(bytes, approx: true);
            yield return Info("running", $"{run.Model} (port {run.Port}, started {run.Started}{size}) {g.Dot} gatto serve stop {run.Model} to eject");
        }
    }

    //2. gatto.json parses and has no unknown keys
    private static Row CheckConfig(GattoConfig? config, string? error, string configPath) =>
        config is not null ? Passed("gatto.json", "parses") : Failed("gatto.json", AfterName(error!, "gatto.json"), $"edit {configPath}");

    //3. models consistent
    private static Row CheckModels(
        string modelsDir, string usualWeights, string weightsRoot, IReadOnlyList<string> modelIds,
        IReadOnlyDictionary<string, (Model? Model, string? Error)> loadedModels, Gatto.Terminal.GlyphSet g)
    {
        //the weight files' folder is said only where the user moved it, in its usual place it is under the home the top line names
        var elsewhere = string.Equals(Path.GetFullPath(weightsRoot), Path.GetFullPath(usualWeights), Gatto.Core.PathCase.Comparison)
            ? "" : $" {g.Dot} weights in {weightsRoot}";
        if (modelIds.Count == 0) return Passed("models", "none configured" + elsewhere);

        var problems = new List<string>();
        foreach (var id in modelIds)
        {
            var (model, error) = loadedModels[id];
            if (error is not null) { problems.Add($"'{id}': {error}"); continue; }
            //shared with audition's pre-flight, and shard-aware because a split model is the whole set, so a missing shard cannot serve
            var gone = Gatto.Core.Acquire.ModelDiscovery.MissingFiles(
                model!.Profile.ActivePath, model.Profile.MmProj);
            if (gone.Model is { Count: > 0 } weights)
                problems.Add($"'{id}': model file not found at {weights[0]}"
                    + (weights.Count > 1 ? $" (and {weights.Count - 1} more of its shards)" : ""));
            //the projector gets its own sentence naming it, a missing mmproj starts a server that dies inside llama.cpp
            if (gone.Projector is { Count: > 0 } projector)
                problems.Add($"'{id}': the vision projector it loads is not found at {projector[0]}");
        }

        return problems.Count == 0
            ? Passed("models", $"{modelIds.Count}, all consistent" + elsewhere)
            : Failed("models", problems, $"fix the listed model(s) or their files under {modelsDir}");
    }

    //4. roles parse and validate
    private static Row CheckRoles(string rolesDir, string home, GattoConfig? config, Gatto.Terminal.GlyphSet g, List<string> conflicts)
    {
        var names = RoleFile.ListNames(rolesDir);
        //a home with no role file is a working home, the seat with no role needs none
        const string none = "no role files found";

        if (config is null) return names.Count == 0 ? Passed("roles", none) : NotChecked("roles", NoConfig);

        var problems = new List<string>();
        var saidOnce = new HashSet<string>(StringComparer.Ordinal);   //an endpoint's companion line is said once however many roles resolve there
        foreach (var name in names)
        {
            RoleFile role;
            try { role = RoleFile.Load(rolesDir, name); }
            catch (GattoConfigException ex) { problems.Add($"'{name}': {ex.Message}"); continue; }

            var endpointName = role.Endpoint ?? config.DefaultEndpoint;
            string? saved;
            string savedIn;
            if (config.Endpoints.TryGetValue(endpointName, out var ep))
            {
                //a bare launch takes the first listed model when nothing is saved, so a listed endpoint has a model either way
                saved = config.ModelDefaultFor(endpointName) ?? (ep.Models is { Count: > 0 } listed ? listed[0] : null);
                savedIn = "gatto.json";
            }
            else
            {
                //doctor runs no extension, so with no companion file it cannot know whether the launch has a model and leaves it to the launch
                IReadOnlyList<(string File, string? Model)> found;
                try { found = CompanionDefaults.Scan(home, endpointName); }
                catch (GattoConfigException ex) { if (saidOnce.Add(endpointName)) conflicts.Add(ex.Message); continue; }
                if (found.Count == 0) continue;
                if (found.Count > 1)
                {
                    if (saidOnce.Add(endpointName))
                        conflicts.Add($"endpoint '{endpointName}': defaults.{endpointName} is in {found.Count} companion files: {string.Join(", ", found.Select(f => f.File))}");
                    continue;
                }
                (savedIn, saved) = found[0];
            }

            //the same EffectiveModel precedence the launch uses, and a cloud role with no model fails here too, so the condition needs no isLocal guard
            var effectiveModel = RoleFile.EffectiveModel(role, null, saved);
            if (effectiveModel is null)
            {
                if (endpointName == "local" && NoModelYet(config)) continue;   //the server row says it once, for every role that has no model of its own
                //a role with no model is the normal unconfigured state, so the line names the first-run fix
                problems.Add($"'{name}': no model configured yet {g.Dot} set defaults.{endpointName}.model in {savedIn}, " +
                    "add \"model\" to this role, or launch with -m <model>");
            }
        }

        //the key names the role a bare launch runs, and a name with no file would refuse every bare launch
        if (config.DefaultRole is { } dr && !RoleFile.IsDefault(dr) && !names.Contains(dr, StringComparer.OrdinalIgnoreCase))
            problems.Add($"default_role names '{dr}', and {Path.Combine("roles", dr + ".json")} does not exist");

        return problems.Count == 0
            ? Passed("roles", (names.Count == 0 ? none : $"{names.Count}, all valid")
                + (config.DefaultRole is { } named ? $" {g.Dot} default_role is {named}" : ""))
            : Failed("roles", problems, $"fix the listed role file(s) under {rolesDir}");
    }

    //measured and never refused: one info row per role and ground its tint reads under 4.5:1 on, the light colour on white and the dark one on black
    private static List<Row> CheckTintContrast(string rolesDir)
    {
        var lines = new List<Row>();
        var black = Theme.ParseTint("#000000");
        var white = Theme.ParseTint("#FFFFFF");
        foreach (var name in RoleFile.ListNames(rolesDir))
        {
            RoleFile role;
            try { role = RoleFile.Load(rolesDir, name); }
            catch (GattoConfigException) { continue; }   //the roles check already names a file that does not load
            if (role.Tint is not { } tint) continue;
            var light = role.TintLight ?? tint;
            var onBlack = Theme.ContrastRatio(Theme.ParseTint(tint), black);
            var onWhite = Theme.ContrastRatio(Theme.ParseTint(light), white);
            if (onBlack < 4.5)
                lines.Add(Info("tint", $"{name} {tint} reads at {RatioText(onBlack)}:1 on black"));
            if (onWhite < 4.5)
                lines.Add(Info("tint", $"{name} {light} reads at {RatioText(onWhite)}:1 on white"));
        }
        return lines;
    }

    //the weight of the sessions and blobs of the whole home and of this folder's mailbox, three info rows that never judge
    private static IEnumerable<Row> CheckStores(string home, string cwd, Gatto.Terminal.GlyphSet g)
    {
        yield return Weigh("sessions", null, Path.Combine(home, "sessions"), StoreWeight.IsTranscript, recurse: false);
        yield return Weigh("blobs", "image", Path.Combine(home, "blobs"), _ => true, recurse: false);
        yield return Weigh("mailbox", "letter", Path.Combine(Gatto.Core.Home.GattoFolder.DataFor(cwd, home), "mailbox"), StoreWeight.IsLetter, recurse: true);

        Row Weigh(string store, string? noun, string folder, Func<string, bool> isItem, bool recurse)
        {
            try { return Info(store, StoreWeight.Text(noun, StoreWeight.Of(folder, isItem, recurse), g.Dot)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Info(store, $"not weighed {g.Dot} {ex.Message}"); }
        }
    }

    //floored to one decimal, so a colour flagged under 4.5 never prints as 4.5
    private static string RatioText(double ratio) =>
        (Math.Floor(ratio * 10) / 10).ToString("F1", CultureInfo.InvariantCulture);

    //extensions compile
    private static Row CheckExtensions(string home, string extensionsDir, Gatto.Terminal.GlyphSet g,
        IReadOnlySet<string>? shippedHistorical)
    {
        var failures = ExtensionHost.CompileCheck(extensionsDir);   //compiles the script, nothing runs it
        var count = ExtensionDiscovery.Discover(extensionsDir).Count;
        if (failures.Count == 0)
            return Passed("extensions", count == 0 ? "none" : $"{count} compile");

        //doctor stays read-only, so an older unmodified shipped copy that fails to compile reads as the next launch's repair
        var stale = shippedHistorical is null
            ? ShippedExtensions.StaleShippedPaths(home)
            : ShippedExtensions.StaleShippedPaths(home, ShippedExtensions.Files, shippedHistorical);

        var blocking = new List<string>();
        var excused = new List<string>();
        foreach (var f in failures)
        {
            var hit = stale.FirstOrDefault(s => f.StartsWith(
                Path.GetFullPath(Path.Combine(home, s.Replace('/', Path.DirectorySeparatorChar))),
                StringComparison.OrdinalIgnoreCase));
            if (hit is null) { blocking.Add(f); continue; }
            var name = Path.GetFileName(hit);
            if (!excused.Contains(name, StringComparer.Ordinal)) excused.Add(name);
        }

        if (blocking.Count > 0)
            return Failed("extensions", blocking, $"fix the listed extension script(s) under {extensionsDir}");

        var named = string.Join("; ", excused.Select(e => $"{e} is an older shipped copy, the next gatto launch updates it"));
        return Passed("extensions", $"{count} compile {g.Dot} {named}");
    }

    //a companion file the launch would refuse on, or two that carry one endpoint, is a failed row and not a silent pass. no row when every companion reads alone
    private static Row? CheckCompanions(string home, string extensionsDir, List<string> conflicts)
    {
        var problems = conflicts.Concat(CompanionDefaults.Broken(home).Select(b => b.Problem)).ToList();
        return problems.Count == 0 ? null : Failed("companions", problems, $"fix or remove the listed file(s) under {extensionsDir}");
    }

    //5. the engines, gatto.json's and each profile's own, grouped by full path so one binary is probed once whatever names it. the ones that start share a row, and one that does not has its own
    private List<Row> CheckEngines(string home, GattoConfig? config, IReadOnlyList<string> modelIds,
        Dictionary<string, (Model? Model, string? Error)> loadedModels, Gatto.Terminal.GlyphSet g)
    {
        var rows = new List<Row>();
        var engines = new List<EngineUse>();
        if (CheckGlobalEngineSet(config, modelIds, g) is { } unset) rows.Add(unset);
        else engines.Add(new EngineUse(config!.LlamaServer!, Global: true));

        //serve starts the profile's own engine instead of the global one, so each one it names joins the engine of its path
        foreach (var (id, (model, _)) in loadedModels.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (model?.Profile.LlamaServer is not { } path || string.IsNullOrWhiteSpace(path)) continue;
            var key = EngineKey(path);
            var use = engines.FirstOrDefault(e => string.Equals(EngineKey(e.Path), key, StringComparison.OrdinalIgnoreCase));
            if (use is null) engines.Add(use = new EngineUse(path, Global: false));
            use.Profiles.Add(id);
        }

        var start = new List<string>();
        var failed = new List<Row>();
        foreach (var use in engines)
            if (CheckEngine(use, g) is { } fault) failed.Add(fault);
            else start.Add(EngineName(use.Path, home) + UsedBy(use));
        if (start.Count > 0) rows.Add(Passed("engines", string.Join($" {g.Dot} ", start)));
        return [.. rows, .. failed];
    }

    //one engine path and what names it, gatto.json and the profiles in id order
    private sealed record EngineUse(string Path, bool Global)
    {
        public List<string> Profiles { get; } = new();
    }

    //a path that cannot be made full is compared as written, its row then says it does not exist
    private static string EngineKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    //an engine gatto keeps goes by its folder's name, in this home or in the usual one. any other goes by its path
    internal static string EngineName(string path, string home)
    {
        var folder = Path.GetDirectoryName(EngineKey(path));
        var keep = Path.GetDirectoryName(folder);
        return keep is not null && new[] { home, GattoHome.Usual() }.Any(h => string.Equals(keep, Path.GetFullPath(Path.Combine(h, "llama")), Gatto.Core.PathCase.Comparison))
            ? Path.GetFileName(folder)! : path;
    }

    //the global engine is set when a local model needs one, null when it is and its path goes to the probe
    private static Row? CheckGlobalEngineSet(GattoConfig? config, IReadOnlyList<string> modelIds, Gatto.Terminal.GlyphSet g)
    {
        if (modelIds.Count == 0) return Passed("engines", $"skipped {g.Dot} no local models configured");
        if (config is null) return NotChecked("engines", NoConfig);
        if (string.IsNullOrWhiteSpace(config.LlamaServer))
            return Failed("engine", "not set", "set \"llama_server\" in gatto.json to your " + Gatto.Core.OsWords.Server + " path");

        return null;
    }

    //one engine path: present, then its --version probe read for shape. null when it is the server and starts, else the row that names who uses it and what to fix
    private Row? CheckEngine(EngineUse use, Gatto.Terminal.GlyphSet g)
    {
        var path = use.Path;
        if (!File.Exists(path))
            return Failed("engine", $"{path} does not exist", $"fix \"llama_server\" in "
                + JoinAnd([.. use.Global ? new[] { "gatto.json" } : [], .. use.Profiles.Select(id => Path.Combine("models", id, "profile.json"))])
                + $" to point at your {Gatto.Core.OsWords.Server}");

        var who = use.Profiles.Count == 0 ? "" : $", the engine of {JoinAnd([.. use.Global ? new[] { "gatto.json" } : [], .. use.Profiles])}";
        Row Fault(string what, params string[] fix) => Failed("engine", $"{path}{who} {g.Dot} {what}", fix);

        //probe --version under a 5 second deadline, existence is not shape, and probeBinary is the test seam while production runs the real probe
        var probe = (probeBinary ?? (p => LlamaServerProbe.Run(p, TimeSpan.FromSeconds(5))))(path);
        return probe.Shape switch
        {
            ProbeShape.ClassicServer => null,
            ProbeShape.TimedOut => Fault(probe.Detail, $"check this is {Gatto.Core.OsWords.Server} and not a hung binary"),
            ProbeShape.NotClassic => Fault(probe.Detail),
            //the config names one of the release's other programs, so name the server file that belongs there
            ProbeShape.KnownSibling when probe.SiblingName is { Length: > 0 } sibling =>
                Fault($"that is {sibling}, not the server", $"point it at {Gatto.Core.Acquire.LlamaSiblings.ServerName} in the same folder"),
            //the missing C++ runtime is the one cause named here, it rests on an exclusion rather than a guess
            ProbeShape.DllNotFound when probe.VcRuntimeAbsent => Fault(probe.Detail, "install the Microsoft \"Visual C++ Redistributable (x64)\""),
            //no discriminator means no cause, so hint at the folder rather than assert CUDA
            ProbeShape.DllNotFound => Fault(probe.Detail, "check everything from the download was extracted into the same folder "
                + "(a CUDA build also needs its cudart zip extracted beside it)"),
            _ => Fault(probe.Detail, $"check the binary is the classic {Gatto.Core.OsWords.Server}"),
        };
    }

    //who else starts this engine: nothing for gatto.json alone, else the count of profiles on it
    private static string UsedBy(EngineUse use) =>
        use.Profiles.Count == 0 ? "" : (use.Global ? ", gatto.json and " : ", ") + Plural.Of(use.Profiles.Count, "profile");

    //a, b and c, so a failing row names every file to fix in one sentence
    private static string JoinAnd(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Join("", items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    //6. this folder's grants in the home parse
    private static Row CheckPermissions(string home, string cwd)
    {
        var path = PermissionStore.PathFor(home, cwd);
        if (!File.Exists(path)) return Passed("permissions", "none granted for this folder");

        //reuse the warning Load already produces as the failure text, rather than parsing the file again
        var store = PermissionStore.Load(home, cwd, out var warning);
        if (warning is not null) return Failed("permissions", warning, $"fix or delete {path}");
        //the file stays when its last grant is revoked, so it is what it holds that counts
        return Passed("permissions", store.ListEntries().Count > 0 || store.Wild == true || store.AttachMany ? "some granted for this folder" : "none granted for this folder");
    }

    //7. context files: the files actually loaded for this folder, through the same Collect call the launch makes. paths in load order, the nearest last
    private static Row CheckContextFiles(string home, string cwd, GattoConfig? homeConfig, FolderSettings project,
        Gatto.Terminal.GlyphSet g)
    {
        var defaultPath = Path.Combine(home, "GATTO.md");
        if (homeConfig is null) return NotChecked("context files", NoConfig);
        if (project.Refused) return NotChecked("context files", ProjectRefused);

        var config = project.Over(homeConfig);
        var files = ContextFiles.Collect(cwd, config.ContextCompat, config.ContextHome ? defaultPath : null);

        if (files.Count > 0)
        {
            //ask the set whether it holds the home file (the home folder can be an ancestor of cwd, then it's in the set too)
            var listsHome = files.Any(f => PathsEqual(f.Path, defaultPath));
            var note = listsHome ? "" : config.ContextHome ? HomeNote(defaultPath, g) : $" {g.Dot} home layer off";
            note += CwdFileNote(g, cwd, files, config.ContextCompat, config.ContextHome ? defaultPath : null);
            //name the shadowed file, or a compat that did nothing reads as one that works
            var shadowed = ContextFiles.ShadowedFallbacks(files.Select(f => f.Path));
            if (shadowed.Count > 0)
                note += $" {g.Dot} shadowed by GATTO.md: " + string.Join(", ", shadowed.Select(p => Short(p, cwd)));
            return Passed("context files", string.Join($" {g.Right} ", files.Select(f => Short(f.Path, cwd))) + note);
        }

        //the empty arm is green and uses the same WhyMissing classification as the non-empty one, so a comment-only home file is never denied
        var cwdNote = CwdFileNote(g, cwd, files, config.ContextCompat, config.ContextHome ? defaultPath : null);
        return Passed("context files", "none loaded " + g.Dot + " " + (config.ContextHome ? EmptySet(defaultPath, g)
            : $"no GATTO.md here or above it, and context_files.home is false {g.Dot} "
                + $"write a GATTO.md for this project, or set home back to true in {(project.Settings?.Sets("context_files.home") == true ? Short(project.Path, cwd) : "gatto.json")}") + cwdNote);
    }

    //the reason comes from ContextFiles.WhyMissing, so a note never says the home file is missing when it is there. a home without one is usual and gets no note
    private static string HomeNote(string homePath, Gatto.Terminal.GlyphSet g) =>
        ContextFiles.WhyMissing(homePath) switch
        {
            ContextFiles.MissingReason.Absent => "",
            ContextFiles.MissingReason.Unreadable => $" {g.Dot} home GATTO.md not readable",
            ContextFiles.MissingReason.CommentOnly => $" {g.Dot} home GATTO.md is comment-only",
            _ => $" {g.Dot} home GATTO.md not loaded",
        };

    //the empty-set sentence comes from the same WhyMissing the non-empty arm uses, and only Absent says the file is not there
    private static string EmptySet(string homePath, Gatto.Terminal.GlyphSet g) =>
        ContextFiles.WhyMissing(homePath) switch
        {
            ContextFiles.MissingReason.CommentOnly =>
                $"no GATTO.md here or above it, and the home GATTO.md is comment-only {g.Dot} run /init in the REPL to write one",
            ContextFiles.MissingReason.Unreadable =>
                $"no GATTO.md here or above it, and the home GATTO.md is not readable {g.Dot} fix its permissions, or write a GATTO.md for this project",
            _ => $"no GATTO.md in the home, here, or above it {g.Dot} run /init in the REPL to write one",
        };

    //report this folder's own GATTO.md whenever it is not in the set, and every file above it the walk picks and the strip empties. homeNamed is the home file the home note already names
    private static string CwdFileNote(Gatto.Terminal.GlyphSet g, string cwd, IReadOnlyList<(string Path, string Content)> files, bool compat, string? homeNamed)
    {
        var ancestors = string.Concat(ContextFiles.CommentOnlyAncestors(cwd, compat)
            .Where(p => homeNamed is null || !PathsEqual(p, homeNamed))
            .Select(p => $" {g.Dot} {Short(p, cwd)} is comment-only"));
        var here = Path.Combine(cwd, "GATTO.md");
        if (files.Any(f => PathsEqual(f.Path, here))) return ancestors;
        return ContextFiles.WhyMissing(here) switch
        {
            ContextFiles.MissingReason.CommentOnly => $" {g.Dot} GATTO.md here is comment-only",
            ContextFiles.MissingReason.Unreadable => $" {g.Dot} GATTO.md here is not readable",
            _ => "",
        } + ancestors;
    }

    //8. project memory: whether memory is on for this folder and which file turned it off
    private static Row CheckMemory(string cwd, GattoConfig? home, FolderSettings project, Gatto.Terminal.GlyphSet g)
    {
        if (home is null) return NotChecked("memory", NoConfig);
        //off in the home is off whatever the project says, so the file to edit is the home's
        if (!home.MemoryEnabled) return Passed("memory", $"disabled by \"memory\": {{\"enabled\": false}} in gatto.json {g.Dot} no facts are read or written");
        if (project.Refused) return NotChecked("memory", ProjectRefused);

        var config = project.Over(home);
        if (!config.MemoryEnabled) return Passed("memory", $"disabled by the project {g.Dot} no facts are read or written");

        var facts = MemoryDir.FactFiles(MemoryDir.FindProjectRoot(cwd)).Count;
        //a budget somebody set says who, and one derived from the model's context says nothing more
        var budget = config.MemoryIndexBudget is not int set ? $"{GattoApp.DerivedMemoryBudget(null)}"
            : $"{set}, set by {(project.Settings?.Sets("memory.index_budget") == true ? "the project" : "gatto.json")}";
        return Passed("memory", $"{Plural.Of(facts, "fact")} {g.Dot} index budget {budget}");
    }

    private static string Short(string path, string cwd) => PathWords.Short(path, cwd);

    internal static string Tilde(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 && path.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? "~" + path[profile.Length..]
            : path;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), Gatto.Core.PathCase.Comparison);

    private const string ProjectRefused = "the project's file is refused";

    //the folder's own settings file: what it sets, or what is wrong with it
    private static Row CheckProjectSettings(string cwd, FolderSettings project)
    {
        const string name = "project";
        var path = Short(project.Path, cwd);
        if (project.Fault is { } fault) return Failed(name, AfterName(fault, path), $"fix {path}");
        return project.Settings is not { } own ? Passed(name, $"no custom settings ({path} not found)")
            : Passed(name, own.Held.Count == 0 ? "sets nothing" : "sets " + string.Join(", ", own.Held));
    }

    //a fault opens with the name of the file, which the row or its fix says too, so the text starts at what is wrong
    private static string AfterName(string fault, string file)
    {
        foreach (var opening in new[] { file + " has an invalid ", file + " " })
            if (fault.StartsWith(opening, StringComparison.Ordinal)) return fault[opening.Length..];
        return fault;
    }

    //the folder's settings as a launch here would read them, with the fault when they did not load. refused means the launch would stop on it
    private sealed record FolderSettings(string Path, ProjectSettings? Settings, string? Fault, bool Refused)
    {
        public GattoConfig Over(GattoConfig home) => Settings?.Over(home) ?? home;

        public static FolderSettings Read(string cwd, string home)
        {
            var path = ProjectSettings.PathFor(cwd, home);
            try
            {
                var settings = ProjectSettings.Read(cwd, home, out var notRead, p => Short(p, cwd));
                return new(path, settings, notRead, Refused: false);
            }
            catch (GattoConfigException ex) { return new(path, null, ex.Message, Refused: true); }
        }
    }
}

//the endpoint, model and role defaults plus the serve state and the session count for this folder. read-only, reusing StatusAsync and CountForCwd
public static class Status
{
    //a contributed default endpoint's model comes from the one companion file that carries it, named so the reader knows where it was read
    internal static string StatusDefaultModel(string home, GattoConfig config)
    {
        if (config.Endpoints.ContainsKey(config.DefaultEndpoint)) return config.DefaultModel ?? "(none)";
        IReadOnlyList<(string File, string? Model)> found;
        try { found = CompanionDefaults.Scan(home, config.DefaultEndpoint); }
        catch (GattoConfigException) { return "(none; a companion file does not read, see gatto doctor)"; }
        return found.Count switch
        {
            0 => "(none)",
            1 => found[0].Model is { } m ? $"{m} ({Path.Combine("extensions", Path.GetFileName(found[0].File))})" : "(none)",
            _ => $"(none; {found.Count} companion files carry {config.DefaultEndpoint}, see gatto doctor)",
        };
    }

    public static async Task<int> RunAsync(string home, string cwd, TextWriter output, HttpClient http, int width, CancellationToken ct)
    {
        //no status header here, CommandBanner already prints the command's name and version
        output.WriteLine($"home: {home}");

        GattoConfig? config = null;
        try { config = GattoConfig.Load(home); }
        catch (GattoConfigException ex) { output.WriteLine($"gatto.json: {ex.Message}"); }

        if (config is not null)
        {
            //status runs no extension, so a default endpoint outside gatto.json is named as one an extension may contribute
            var where = config.Endpoints.TryGetValue(config.DefaultEndpoint, out var ep)
                ? ep.BaseUrl ?? "(derived from the active model's port)"
                : "not in gatto.json, an extension may contribute it";
            output.WriteLine($"endpoint: {config.DefaultEndpoint} ({where})");
            output.WriteLine($"default model: {StatusDefaultModel(home, config)}");
        }
        //the seat a bare gatto starts in, the one place the config key is named beside it
        output.WriteLine(config?.DefaultRole is { } dr && !RoleFile.IsDefault(dr)
            ? $"role: {dr} (default_role; override with gatto <role>)"
            : "role: default (override with gatto <role>)");

        var binary = config?.LlamaServer ?? "";
        var manager = GattoApp.ManagerFor(home, binary, () => new ServeManager(home, binary, spawn: null, lookup: null,
            http, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        //this report is plain text, so the surface takes no theme
        var glyphs = CommandBanner.GlyphsFor(home);
        var elsewhere = config?.DefaultEndpoint is { } d && d != "local" ? d : null;
        await manager.StatusAsync(
            new ServeLines(new CliSurface(output, null, glyphs), glyphs, elsewhere: elsewhere), width, ct).ConfigureAwait(false);

        var sessions = new SessionStore(home, cwd);
        output.WriteLine($"sessions for this project: {sessions.CountForCwd()}");
        return 0;
    }
}
