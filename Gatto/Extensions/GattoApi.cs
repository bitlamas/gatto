using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Client;
using Gatto.Core.Commands;
using Gatto.Core.Home;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Core.Web;

namespace Gatto.Extensions;

//tools and hooks staged by one extension load and committed only after the whole script runs clean. a read-class tool skips the permission gate
public sealed class StagedRegistrations
{
    public IReadOnlyList<(ITool Tool, bool ReadClass)> Tools { get; }
    public IReadOnlyList<(string Evt, Func<HookPayload, Task> Handler)> Hooks { get; }

    //the extension's one line of standing policy, null when it declared none (a load with a line and no tools is valid)
    public string? Policy { get; }

    //the extension's one context provider, null when it registered none
    public Func<ContextRequest, string?>? Context { get; }

    //the endpoints the extension contributes, by the name -e takes
    public IReadOnlyList<(string Name, EndpointConfig Config)> Endpoints { get; }

    //the slash commands the extension registers, committed in this order and refused one at a time on a collision
    public IReadOnlyList<(string Name, string Args, string Summary, Func<string, CancellationToken, Task<CommandAnswer>> Handler)> Commands { get; }

    public StagedRegistrations(
        IReadOnlyList<(ITool Tool, bool ReadClass)> tools,
        IReadOnlyList<(string Evt, Func<HookPayload, Task> Handler)> hooks,
        string? policy,
        IReadOnlyList<(string Name, EndpointConfig Config)>? endpoints = null,
        IReadOnlyList<(string Name, string Args, string Summary, Func<string, CancellationToken, Task<CommandAnswer>> Handler)>? commands = null,
        Func<ContextRequest, string?>? context = null)
    {
        Context = context;
        Tools = tools;
        Hooks = hooks;
        Policy = policy;
        Endpoints = endpoints ?? Array.Empty<(string, EndpointConfig)>();
        Commands = commands ?? Array.Empty<(string, string, string, Func<string, CancellationToken, Task<CommandAnswer>>)>();
    }
}

//the surface a .csx extension sees as the global Gatto, registrations stage until TakeStaged, and reads expose only what the host wired in
public sealed class GattoApi
{
    //bump on any additive change to this surface, the extension cache hash includes the version so a host upgrade recompiles every .csx
    public const string HostApiVersion = "11";

    private static readonly Regex NameRx = new(@"\A[a-z0-9_]+\z", RegexOptions.Compiled);   //a dollar anchor also matches before a final newline
    private static readonly string[] ValidEvents = { "tool_call", "tool_result", "message_end", "session_summary" };

    //the character budget for a policy line, measured from the shipped prompt lines (each one sits in every session's prefix)
    private const int MaxPolicyLine = 200;

    private readonly Action<string> _log;
    private List<(ITool Tool, bool ReadClass)> _tools = new();
    private List<(string Evt, Func<HookPayload, Task> Handler)> _hooks = new();
    private string? _policy;
    private Func<ContextRequest, string?>? _context;
    private readonly Func<SessionSeat?>? _session;
    private List<(string Name, EndpointConfig Config)> _endpoints = new();
    private List<(string Name, string Args, string Summary, Func<string, CancellationToken, Task<CommandAnswer>> Handler)> _commands = new();

    public string Home { get; }
    public string Cwd { get; }
    public GattoHttp Http { get; }
    public GattoLedger Ledger { get; }
    public GattoUi Ui { get; }
    public GattoConfigSurface Config { get; }

    //the extension whose registrations are being staged, null before BeginExtension (for diagnostics and logs)
    public string? CurrentExtension { get; private set; }

    public GattoApi(
        string home,
        string cwd,
        Func<string, FetchOptions?, CancellationToken, Task<FetchResult>> fetch,
        Action<string, string?, bool> recordFetch,
        Func<IUserPrompter?> prompter,
        Action<string> log,
        Func<string, JsonElement?>? configSection = null,
        bool canAsk = false,
        Func<SessionSeat?>? session = null)
    {
        _session = session;
        Home = home;
        Cwd = cwd;
        Http = new GattoHttp(fetch);
        Ledger = new GattoLedger(recordFetch);
        Ui = new GattoUi(prompter, canAsk);
        Config = new GattoConfigSurface(configSection);
        _log = log;
    }

    public void Log(string message) => _log(message);

    //stage a pre-built tool, its name, description and schema are checked now so a bad tool fails at load
    public void Register(ITool tool, bool readClass = false)
    {
        if (tool is null) throw new InvalidOperationException("tool must not be null");
        ValidateName(tool.Name);
        ValidateDescription(tool.Name, tool.Description);
        if (tool.ParametersSchema.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"tool '{tool.Name}' parametersSchema must be a JSON object");
        _tools.Add((tool, readClass));
    }

    //stage a tool defined by a delegate, the schema is parsed once and cloned so it outlives the parse document
    public void Register(
        string name,
        string description,
        string parametersSchema,
        Func<JsonElement, IToolContext, CancellationToken, Task<ToolResult>> execute,
        bool readClass = false)
    {
        ValidateName(name);
        ValidateDescription(name, description);
        if (execute is null) throw new InvalidOperationException($"tool '{name}' execute delegate must not be null");
        var schema = ParseObjectSchema(name, parametersSchema);
        _tools.Add((new DelegateTool(name, description, schema, execute), readClass));
    }

    //stage a hook subscription, tool_result hooks only observe (the result-rewriting OnToolResult seam stays core-owned)
    public void On(string evt, Func<HookPayload, Task> handler)
    {
        if (Array.IndexOf(ValidEvents, evt) < 0)
            throw new InvalidOperationException(
                $"unknown event '{evt}' — valid: {string.Join(", ", ValidEvents)}");
        if (handler is null) throw new InvalidOperationException($"handler for '{evt}' must not be null");
        _hooks.Add((evt, handler));
    }

    //the extension's one line of standing policy (when to reach for its tools), a second declaration fails the load
    public void Policy(string line)
    {
        if (_policy is not null)
            throw new InvalidOperationException(
                $"extension '{CurrentExtension}' declares a second policy line — one is the budget");
        var trimmed = line?.Trim() ?? "";
        if (trimmed.Length == 0)
            throw new InvalidOperationException(
                $"extension '{CurrentExtension}' policy line must not be empty");
        //one line is enforced on the text, so a tab is rejected the same as a newline
        if (trimmed.Any(char.IsControl))
            throw new InvalidOperationException(
                $"extension '{CurrentExtension}' policy line must be one line");
        if (trimmed.Length > MaxPolicyLine)
            throw new InvalidOperationException(
                $"extension '{CurrentExtension}' policy line is {trimmed.Length} characters — the budget is {MaxPolicyLine}");
        _policy = trimmed;
    }

    //the extension's one block of prefix text, read where the memory index is read and never per request. a second declaration fails the load
    public void Context(Func<ContextRequest, string?> provider)
    {
        if (provider is null)
            throw new InvalidOperationException($"extension '{CurrentExtension}' context provider must not be null");
        if (_context is not null)
            throw new InvalidOperationException(
                $"extension '{CurrentExtension}' declares a second context provider, one is the budget");
        _context = provider;
    }

    //the live session and its seat, read at each call, for a command and a hook. a script loads and an endpoint logs in before any seat exists
    public SessionSeat Session => _session?.Invoke()
        ?? throw new InvalidOperationException("Gatto.Session has no seat until the launch has picked its role, read it inside a command or a hook");

    //stage an endpoint the user selects with -e, its base URL without /v1 and each callback a seam core calls
    public void Endpoint(
        string name,
        string baseUrl,
        int? context = null,
        string? thinking = null,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? headers = null,
        Func<JsonElement, Allowance?>? quota = null,
        IReadOnlyList<string>? models = null,
        Func<LoginScreen, CancellationToken, Task<string>>? login = null,
        Func<bool>? loggedIn = null,
        Action? logout = null,
        Func<int, string, CancellationToken, Task<bool>>? retry = null,
        Func<CancellationToken, Task<ModelCatalogue>>? catalogue = null,
        Func<CancellationToken, Task<IReadOnlyList<Allowance>>>? usage = null,
        Func<JsonElement, decimal?>? cost = null,
        string wire = "chat",
        Func<int, string, int, Resend?>? resend = null)
    {
        if (name is null || !NameRx.IsMatch(name))
            throw new InvalidOperationException($"endpoint name '{name}' must match [a-z0-9_]+");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException($"endpoint '{name}' baseUrl must be an absolute https URL, or http on loopback");
        var spoken = wire switch
        {
            "chat" => Wire.Chat,
            "responses" => Wire.Responses,
            _ => throw new InvalidOperationException($"endpoint '{name}' wire must be chat or responses"),
        };
        //the chat client appends /v1 itself, so a base that already ends in it would post to /v1/v1
        if (spoken == Wire.Chat && uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"endpoint '{name}' baseUrl must not end in /v1, gatto adds it");
        if (context is <= 0)
            throw new InvalidOperationException($"endpoint '{name}' context must be a positive token count");
        if (_endpoints.Any(e => e.Name == name))
            throw new InvalidOperationException($"endpoint '{name}' is contributed twice by this extension");
        //a login with no way to say it already happened would run at every launch and refuse every -p
        if (login is not null && loggedIn is null)
            throw new InvalidOperationException($"endpoint '{name}' has a login and no loggedIn, which says whether a usable secret exists");
        if (models is not null && (models.Count == 0 || models.Any(string.IsNullOrWhiteSpace) || models.Distinct(StringComparer.Ordinal).Count() != models.Count))
            throw new InvalidOperationException($"endpoint '{name}' models must be a list of distinct names, the first one the default");
        _endpoints.Add((name, new EndpointConfig(baseUrl, Context: context, Thinking: ParseThinkingMap(name, thinking), Headers: headers, Quota: quota,
            Models: models?.ToList(), Login: login, LoggedIn: loggedIn, Logout: logout, Retry: retry, Catalogue: catalogue,
            Usage: usage, Cost: cost, Resend: resend, Wire: spoken)));
    }

    //stage a slash command. the name rule is checked now so a bad name fails at load, the collision check waits for commit where the other files are known
    public void Command(string name, string args, string summary, Func<string, CancellationToken, Task<string>> handler) =>
        Command(name, args, summary, handler is null ? null! : CommandRow.TextHandler(handler));

    //stage a slash command whose handler may answer a listing, which the host draws as a panel
    public void Command(string name, string args, string summary, Func<string, CancellationToken, Task<CommandAnswer>> handler)
    {
        if (name is null || !Gatto.Core.Commands.CommandNames.IsRegistrable(name))
            throw new InvalidOperationException($"command name '{name}' must be a slash and lowercase ASCII letters");
        if (string.IsNullOrWhiteSpace(summary))
            throw new InvalidOperationException($"command '{name}' summary must not be empty");
        if (handler is null)
            throw new InvalidOperationException($"command '{name}' handler must not be null");
        _commands.Add((name, args?.Trim() ?? "", summary.Trim(), handler));
    }

    //start a fresh empty stage for a new extension load, whatever was staged before is dropped
    public void BeginExtension(string name)
    {
        CurrentExtension = name;
        _tools = new();
        _hooks = new();
        _policy = null;
        _context = null;
        _endpoints = new();
        _commands = new();
    }

    //hand back the stage and clear it, so the next load starts empty
    public StagedRegistrations TakeStaged()
    {
        var staged = new StagedRegistrations(_tools, _hooks, _policy, _endpoints, _commands, _context);
        _tools = new();
        _hooks = new();
        _policy = null;
        _context = null;
        _endpoints = new();
        _commands = new();
        return staged;
    }

    //the thinking map as gatto.json writes it, one request-body fragment per level and null for a level that sends nothing
    private static IReadOnlyDictionary<string, JsonElement?>? ParseThinkingMap(string name, string? thinking)
    {
        if (thinking is null) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(thinking); }
        catch (JsonException) { throw new InvalidOperationException($"endpoint '{name}' thinking must be a JSON object"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"endpoint '{name}' thinking must be a JSON object");
            var map = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
                map[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.Clone();
            return map;
        }
    }

    private static void ValidateName(string name)
    {
        if (name is null || !NameRx.IsMatch(name))
            throw new InvalidOperationException($"tool name '{name}' must match [a-z0-9_]+");
    }

    private static void ValidateDescription(string name, string description)
    {
        if (string.IsNullOrWhiteSpace(description))
            throw new InvalidOperationException($"tool '{name}' description must not be empty");
    }

    private static JsonElement ParseObjectSchema(string name, string parametersSchema)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(parametersSchema);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"tool '{name}' parametersSchema must be a JSON object");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"tool '{name}' parametersSchema must be a JSON object");
            //clone detaches the element from the document this method disposes
            return doc.RootElement.Clone();
        }
    }
}

//the fetch handed to extensions, so every URL passes the host's SSRF guard
public sealed class GattoHttp
{
    private readonly Func<string, FetchOptions?, CancellationToken, Task<FetchResult>> _fetch;
    internal GattoHttp(Func<string, FetchOptions?, CancellationToken, Task<FetchResult>> fetch) => _fetch = fetch;
    public Task<FetchResult> FetchAsync(string url, CancellationToken ct) => _fetch(url, null, ct);
    public Task<FetchResult> FetchAsync(string url, FetchOptions options, CancellationToken ct) => _fetch(url, options, ct);
}

//a core section is a top-level key gatto.json accepts, else null (null also means no config, so every script must default). an extension keeps its own settings in its companion file
public sealed class GattoConfigSurface
{
    private readonly Func<string, JsonElement?> _section;
    internal GattoConfigSurface(Func<string, JsonElement?>? section) => _section = section ?? (_ => null);
    public JsonElement? Core(string name) => _section(name);
}

//the citation recorder handed to extensions, it writes through the host's ledger
public sealed class GattoLedger
{
    private readonly Action<string, string?, bool> _record;
    internal GattoLedger(Action<string, string?, bool> record) => _record = record;
    public void RecordFetch(string url, string? content = null, bool searchOnly = false) =>
        _record(url, content, searchOnly);
}

//the prompt surface handed to extensions, with no prompter it throws the same message ask_user does
public sealed class GattoUi
{
    private readonly Func<IUserPrompter?> _prompter;

    internal GattoUi(Func<IUserPrompter?> prompter, bool canAsk)
    {
        _prompter = prompter;
        CanAsk = canAsk;
    }

    //true when someone at a terminal can answer, fixed for the session, false under -p and with stdin redirected
    public bool CanAsk { get; }

    public Task<IReadOnlyList<AskAnswer>> AskAsync(IReadOnlyList<AskQuestion> questions, CancellationToken ct)
    {
        //a null prompter means no interactive surface now, -p or no TTY, and the throw becomes an error tool result rather than a hang
        var prompter = _prompter()
            ?? throw new InvalidOperationException("interactive input unavailable in non-interactive mode");
        return prompter.AskAsync(questions, ct);
    }
}

//an ITool whose behavior is an inline delegate, the schema arrives already parsed and detached
internal sealed class DelegateTool(
    string name,
    string description,
    JsonElement schema,
    Func<JsonElement, IToolContext, CancellationToken, Task<ToolResult>> execute) : ITool
{
    public string Name => name;
    public string Description => description;
    public JsonElement ParametersSchema => schema;
    public Task<ToolResult> ExecuteAsync(JsonElement args, IToolContext ctx, CancellationToken ct) =>
        execute(args, ctx, ct);
}
