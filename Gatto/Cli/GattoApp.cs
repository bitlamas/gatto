using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gatto.Cli.Diagnose;
using Gatto.Cli.Inbox;
using Gatto.Cli.Install;
using Gatto.Cli.Launch;
using Gatto.Cli.Setup;
using Gatto.Cli.Update;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Core.Session;
using Gatto.Core.Web;
using Gatto.Core.Loop;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Memory;
using Gatto.Core.Tools;
using Gatto.Extensions;
using Gatto.Repl;
using Gatto.Repl.Input;
using Gatto.Repl.Prompts;
using Gatto.Repl.Render.Chrome;
using Gatto.Roles;
using Gatto.Roles.Agents;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli;

file sealed class AppToolContext(string cwd, string home, IUserPrompter? prompter, SessionStore sessions,
    Gatto.Core.Sandbox.SandboxState? sandbox) : IToolContext
{
    public string Cwd => cwd;
    public string HomePath => home;
    public IUserPrompter? Prompter => prompter;
    public SessionIdentity? Session => sessions.Identity;
    public IReadOnlyList<string> SessionFiles => new[] { sessions.CurrentPath, sessions.ResumedFrom }.OfType<string>().ToList();
    public Gatto.Core.Sandbox.SandboxState? Sandbox => sandbox;

    //null at construction, and the rich face alone sets it when it starts, so -p and the plain face run the flag in the foreground
    public BackgroundTasks? Tasks { get; set; }

    public Func<bool>? VisionBlind { get; init; }
}

file sealed class OneShotObserver : ITurnObserver
{
    public void OnTextDelta(string t) => Console.Write(t);
    public void OnReasoningDelta(string t) { }
    public void OnToolCallStart(ToolCall c) => Console.Error.WriteLine($"[tool] {c.Name}");
    public void OnToolResult(ToolCall c, ToolResult r) { }
    public void OnWarning(string m) => Console.Error.WriteLine($"! {m}");
    public void OnUsage(Usage u) { }
}

//a -p run compacts like a session, and its summary streams as reasoning so stdout keeps model text
file sealed class OneShotCompaction(
    IChatClient client, string model, AgentLoop loop, Conversation convo, int? window, ContextUsageState usage,
    SessionStore sessions, Func<ComposedSystem> recompose, string dot) : ICompactionHandler
{
    public string? LastFailure { get; private set; }

    public Task<CompactionResult?> CompactAsync(
        CompactionReason reason, string currentUserPrompt, ITurnObserver observer, CancellationToken ct) =>
        CompactAsync(reason, currentUserPrompt, observer, 0, ct);

    public Task<CompactionResult?> CompactAsync(
        CompactionReason reason, string currentUserPrompt, ITurnObserver observer, long traceParent, CancellationToken ct) =>
        CompactAsync(reason, Compactor.PromptOnly(currentUserPrompt, convo), observer, traceParent, ct);

    public async Task<CompactionResult?> CompactAsync(
        CompactionReason reason, TurnSoFar turn, ITurnObserver observer, long traceParent, CancellationToken ct)
    {
        var compactor = new Compactor(client, model, loop.RequestShape, loop.Trace, keepRejectedIn: sessions);
        var summary = await compactor.SummarizeAsync(convo, observer, ct, windowTokens: window, ratio: usage.Ratio, midTurn: true,
            reason: reason.ToString(), traceParent: traceParent, usage: usage);
        LastFailure = compactor.LastFailure;
        if (summary is null) return null;
        var (rebuilt, _) = Compactor.RebuildMidTurn(summary, convo, turn, observer, sessions, recompose, dot);
        return rebuilt;
    }
}

public static class GattoApp
{
    //what bare /model says on a cloud endpoint that lists no models, where a typed name is the whole switch
    internal static string CloudSwitchHint(string endpointName) =>
        $"endpoint {endpointName} lists no models: type /model <name> to switch to any model it serves";

    //a script reads only the keys gatto.json accepts, so no extension setting can live there by habit
    internal static Func<string, JsonElement?> CoreReader(JsonElement? raw) => name =>
        raw is { } r && GattoConfig.TopKeys.Contains(name) && r.TryGetProperty(name, out var top) ? top : null;

    //the help text is the first thing a stranger reads, so it uses the user's words rather than harness. internal so a guard drives the string that ships, since a guard over a copy is an oracle about the copy
    internal const string Help = """
        gatto, a terminal assistant that runs AI models on your own computer
        usage: gatto [role|command] [options]
          roles:    {roles}
          commands: setup | serve start [model] [--detach] | serve stop [model|--all] | serve status | doctor | status | audition [model] [--lite] [--effort <level>] | model | sessions sweep <date> | extensions | update | uninstall | inbox open|off
          options:  -m <model>  -p <prompt>  -e <endpoint>  --effort <level>  --continue[ <id>]  --yes  --sandbox  --version  -h
        """;

    //the bare word help asks for the help, unless the home holds a role by that name, which the user made and must still reach
    internal static bool IsHelpWord(ParsedArgs args, string home) =>
        args.Command == "launch" && string.Equals(args.Role, "help", StringComparison.OrdinalIgnoreCase)
        && !RoleFile.ListNames(Path.Combine(home, "roles")).Any(n => string.Equals(n, args.Role, StringComparison.OrdinalIgnoreCase));

    //the roles line is read from the home at print time, so the help never names a role that is not on disk
    internal static string HelpFor(string home) => HelpText(RoleFile.ListNames(Path.Combine(home, "roles")));

    //what can be typed: the seat with no role first, then every role on disk, unmarked, and an empty folder adds the pattern a user's own file takes
    internal static string HelpText(IReadOnlyList<string> roles)
    {
        var line = string.Join(" | ", roles.Prepend(RoleFile.DefaultName));
        if (roles.Count == 0) line += " | <any " + Gatto.Core.OsWords.Say("~\\.gatto\\roles\\*.json", "~/.gatto/roles/*.json") + ">";
        return Help.Replace("{roles}", line, StringComparison.Ordinal);
    }

    //the null ctx is the production path, and only the outermost return holds a fatal exit open, the inbox wake exit exempt by design
    public static async Task<int> RunAsync(string[] argv) =>
        argv.Length >= 1 && argv[0] == "inbox"
            ? LinuxNeeds.Refusal(argv) ?? await RunAsync(argv, null)
            : FatalPause.Hold(LinuxNeeds.Refusal(argv) ?? await RunAsync(argv, null));

    //a test's hand on the launch login's cancel, carried in its own async flow, and null in production where Esc and Ctrl+C hold it
    internal static readonly AsyncLocal<CancellationTokenSource?> LoginCancelOverride = new();

    //the handshake on the pool, awaited with the caller's token so a cancel ends the wait whatever the script does, null for an empty label
    internal static async Task<string?> RunLogin(Func<LoginScreen, CancellationToken, Task<string>> login, LoginScreen screen, CancellationToken ct)
    {
        var label = await Task.Run(() => login(screen, ct), ct).WaitAsync(ct);
        return string.IsNullOrWhiteSpace(label) ? null : TermText.Sanitize(label.Trim());
    }

    internal static string NoLabel(string endpoint) => $"endpoint {endpoint}: its extension returned no account label";

    //a test's launch probe deadline, carried in its own async flow so a parallel test never sees it, and null in production
    private static readonly AsyncLocal<TimeSpan?> ProbeDeadlineOverride = new();

    //gives a fake server the room the suite's load can take, for as long as the returned scope lives
    internal static IDisposable ProbeDeadlineScope(TimeSpan deadline)
    {
        ProbeDeadlineOverride.Value = deadline;
        return new ProbeDeadlineReset();
    }

    private sealed class ProbeDeadlineReset : IDisposable
    {
        public void Dispose() => ProbeDeadlineOverride.Value = null;
    }

    //a test's manager for every site that builds one, carried like the probe deadline, so no command under test reaches a real process. null in production
    private static readonly AsyncLocal<Func<string, string, ServeManager>?> ManagerFactoryOverride = new();

    internal static IDisposable ManagerScope(Func<string, string, ServeManager> make)
    {
        ManagerFactoryOverride.Value = make;
        return new ManagerFactoryReset();
    }

    private sealed class ManagerFactoryReset : IDisposable
    {
        public void Dispose() => ManagerFactoryOverride.Value = null;
    }

    //every launch, session and serve command site builds its manager here, so a test's scope reaches each one. a site with its own timings passes them as the fallback
    internal static ServeManager ManagerFor(string home, string binary, Func<ServeManager>? otherwise = null) =>
        ManagerFactoryOverride.Value?.Invoke(home, binary) ?? otherwise?.Invoke() ?? new ServeManager(home, binary);

    //a test's own NuGet and temp folders for the sandbox, carried like the probe deadline, so a launch under test never reads or unplants the machine's
    private static readonly AsyncLocal<(string NuGet, string HttpCache, string TempParent)?> SandboxFoldersOverride = new();

    internal static IDisposable SandboxFoldersScope(string nuget, string httpCache, string tempParent)
    {
        SandboxFoldersOverride.Value = (nuget, httpCache, tempParent);
        return new SandboxFoldersReset();
    }

    //the folders a launch takes when no scope names its own, null in production. a test run sets them so the suite never touches the machine's
    internal static (string NuGet, string HttpCache, string TempParent)? SandboxFoldersDefault { get; set; }

    //a test's own seal, so a login under test never asks the machine's keyring. the default covers the whole run and the override one test
    internal static ISecretSeal? LoginSealDefault { get; set; }
    internal static readonly AsyncLocal<ISecretSeal?> LoginSealOverride = new();

    private sealed class SandboxFoldersReset : IDisposable
    {
        public void Dispose() => SandboxFoldersOverride.Value = null;
    }

    //the user folder a launch takes, null in production. a test run sets it so a launch under test reads no skill and spells no home from the machine's
    internal static string? ProfileDefault { get; set; }

    //the folder a launch keeps its compiled extensions in, null in production for the home's own. a test run sets one, since each of its launches starts on an empty home
    internal static string? CompiledDefault { get; set; }

    //the terminal facts a launch takes when no context names its own, null in production. a test run sets them, since the test host's stdin is redirected
    internal static TerminalFacts? TerminalDefault { get; set; }

    //a test's trace switch, carried in its own async flow like the probe deadline, so a parallel test never writes a trace
    private static readonly AsyncLocal<bool> TraceOverride = new();

    internal static IDisposable TraceScope()
    {
        TraceOverride.Value = true;
        return new TraceReset();
    }

    private sealed class TraceReset : IDisposable
    {
        public void Dispose() => TraceOverride.Value = false;
    }

    //a test's console input read as attached, carried like the trace switch, since the test host's own stdin is redirected and a launch under test would never offer ask_user
    private static readonly AsyncLocal<bool> AttachedInputOverride = new();

    internal static IDisposable AttachedInputScope()
    {
        AttachedInputOverride.Value = true;
        return new AttachedInputReset();
    }

    private sealed class AttachedInputReset : IDisposable
    {
        public void Dispose() => AttachedInputOverride.Value = false;
    }

    //a test's answer to the launch's extension question, carried like the trace switch, since the test host has no console to ask on
    private static readonly AsyncLocal<Func<ExtensionSource, bool, ExtensionAcceptance.Answer>?> AcceptAskOverride = new();

    internal static IDisposable AcceptAskScope(Func<ExtensionSource, bool, ExtensionAcceptance.Answer> answer)
    {
        AcceptAskOverride.Value = answer;
        return new AcceptAskReset();
    }

    private sealed class AcceptAskReset : IDisposable
    {
        public void Dispose() => AcceptAskOverride.Value = null;
    }

    //internal, so the harness's ctx never joins the public surface, and no default argument, which would make one-argument calls ambiguous
    internal static async Task<int> RunAsync(string[] argv, CommandContext? ctx)
    {
        var launchedAt = Stopwatch.GetTimestamp();   //the launch span's start, read before any other work
        //first, before anything spawns a child, so a missing DLL kills the process instead of pinning it behind a dialog nobody sees
        ProcessErrorMode.FailFastOnMissingDll();

        //this dispatch stays before the config load, or a broken config silences the child. the word comes from HardwareProbe.ChildWord, which ArgRouter.Reserved reads.
        if (argv.Length == 1 && argv[0] == Gatto.Core.Hardware.HardwareProbe.ChildWord)
        {
            //the child must encode utf-8 here too, since this returns before RunInnerAsync pins Console.OutputEncoding and the parent decodes utf-8
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (Exception) { }

            //write through ctx?.Out so the harness owns the writer, and an OS with no reader answers with the protocol's error line
            (ctx?.Out ?? Console.Out).Write(
                ctx?.ProbeMachine is { } fake ? fake()
                : Gatto.Cli.Hardware.MachineProbeCommand.Report());
            return 0;
        }

        //the inbox dispatch stays before the launch sweeps: a hook runs at every turn's end and must not sweep a folder gatto update is using
        if (argv.Length >= 1 && argv[0] == "inbox")
        {
            try
            {
                var inboxArgs = ArgRouter.Parse(argv);
                //help is the one parse that is not the command, and it falls through to the inner path whose writes are the pinned ones
                if (inboxArgs.Command == "inbox")
                    return await InboxCommand.RunAsync(inboxArgs.Subcommand!, InboxCommand.Io.Production(ctx?.Home ?? GattoHome.Resolve()), inboxArgs.Model);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(HelpFor(ctx?.Home ?? GattoHome.Resolve()));
                return 2;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    Environment.GetEnvironmentVariable("GATTO_DEBUG") == "1" ? ex.ToString() : ex.Message);
                return 1;
            }
        }

        //a folder read per launch, silent and best-effort, since each aside unlocks when its old process exits and the next launch clears it
        SelfInstall.SweepOld(Path.GetDirectoryName(Environment.ProcessPath) ?? "");

        //a killed download leaves a partial behind, so this sweep runs on every launch and never creates the folder
        UpdateDownload.Sweep(ctx?.Home ?? GattoHome.Resolve());

        try
        {
            return await RunInnerAsync(argv, ctx, launchedAt);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                Environment.GetEnvironmentVariable("GATTO_DEBUG") == "1" ? ex.ToString() : ex.Message);
            return ex is GattoConfigException ? 2 : 1;   //a config error nothing nearer caught still leaves as one
        }
    }

    //the label half of a wizard answer, and null when the ask registers no control keys
    internal static string? Label(Gatto.Repl.Prompts.WizardAnswer? a) => a?.Label;

    //the ask a quant command uses, or null when the session cannot ask, in its own method so the conditional has a return type
    private static Func<Gatto.Repl.Prompts.WizardAsk, bool>? Confirming(Gatto.Core.Tools.IUserPrompter? prompter) =>
        prompter is Gatto.Repl.Prompts.IWizardPrompter asker
            ? ask => SwapConfirm.Confirmed(Label(asker.AskOne(ask)))
            : null;

    private static async Task<int> RunInnerAsync(string[] argv, CommandContext? ctx = null, long launchedAt = 0)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (Exception) { }  //a legacy host may refuse this, and it is never fatal

        ParsedArgs args;
        try { args = ArgRouter.Parse(argv); }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(HelpFor(ctx?.Home ?? GattoHome.Resolve()));
            return 2;
        }

        if (args.Command == "help" || IsHelpWord(args, ctx?.Home ?? GattoHome.Resolve())) { Console.WriteLine(HelpFor(ctx?.Home ?? GattoHome.Resolve())); return 0; }
        //the version line takes the context's stamp, so a golden can pin it without going red on every commit
        if (args.Command == "version")
        {
            var v = ctx?.Stamp ?? VersionStamp.Running;
            Console.WriteLine(CommandBanner.VersionLine(v.Version, v.Build, v.Dev));
            return 0;
        }
        if (args.Command == "serve") return await ServeCommand.RunServeAsync(args, ctx);
        if (args.Command == "doctor") return await DoctorCommand.RunDoctorAsync(ctx);
        if (args.Command == "status") return await StatusCommand.RunStatusAsync(ctx);
        if (args.Command == "model") return await SetupCommand.RunModelAsync(args, ctx);
        if (args.Command == "audition") return await AuditionCommand.RunAuditionAsync(args);
        if (args.Command == "uninstall") return await UninstallCommand.RunUninstallAsync(ctx);
        if (args.Command == "sessions") return await SessionsCommand.RunAsync(args, ctx);
        if (args.Command == "extensions") return await ExtensionsCommand.RunAsync(args, ctx);
        if (args.Command == "update")
            return await UpdateCommand.RunAsync(ctx ?? CommandContext.Production(), CancellationToken.None);
        //the wizard falls through to the launch path instead of returning, so the setup screen's start option really starts gatto
        var launchAfterSetup = false;
        if (args.Command == "setup")
        {
            var (setupExit, thenLaunch) = SetupCommand.RunSetup();
            if (!thenLaunch) return setupExit;
            launchAfterSetup = true;
        }
        if (args.Command != "launch" && !launchAfterSetup)
        {
            Console.Error.WriteLine($"{args.Command}: coming in a later plan");
            return 2;
        }

        //one source of truth for the home, so a ctx and this path cannot disagree, and no Production() call when ctx is null
        var home = ctx?.Home ?? GattoHome.Resolve();

        //the glyph set is read once per run, so every painter in this run agrees on the vocabulary
        var glyphs = CommandBanner.GlyphsFor(home);

        //the question is whether the home has no models and no default model, asked before anything can scaffold it. a piped or -p run never sees it.
        if (launchAfterSetup is false && args.Prompt is null
            && (ctx?.Interactive ?? (!Console.IsInputRedirected && !Console.IsOutputRedirected))
            && FirstRunDoor.NotConfigured(home)
            && SelfInstall.Probe(SelfInstall.DefaultDir(), Environment.ProcessPath,
                   File.Exists(SelfInstall.ExeIn(SelfInstall.DefaultDir())), dirOnPath: false,
                   SelfInstall.IsFrameworkDependent(Environment.ProcessPath))
               != InstallState.Installed)
        {
            //the context is built here rather than beside home, so Chrome's terminal query happens only on the branch that paints
            var door = (ctx ?? CommandContext.Production()).Surface();
            door.Say("gatto isn't set up on this machine yet.");
            door.Blank();
            var (offerExit, offerLaunch) = SetupCommand.RunSetup();
            if (!offerLaunch) return offerExit;
            launchAfterSetup = true;
        }

        using var launch = new SessionLaunch(args, home, glyphs, launchedAt, terminal: ctx?.Terminal ?? TerminalDefault ?? TerminalFacts.Read());
        return await launch.RunAsync();
    }

    //the system text and tools a session in this home sends to this model, with no project's context. null when a launch here would refuse
    internal static Gatto.Roles.Audition.SessionPrefix? ComposeSessionPrefix(string home, string? endpoint, string? model)
    {
        try
        {
            using var launch = new SessionLaunch(
                new ParsedArgs("launch", Role: null, Model: model, Prompt: "", Continue: false, Yes: false, Endpoint: endpoint),
                home, CommandBanner.GlyphsFor(home), Stopwatch.GetTimestamp(), bare: true);
            return launch.Prefix();
        }
        //a launch that throws past its own refusals is no prefix, and the check it feeds goes on without one
        catch (Exception) { return null; }
    }

    //the launch of a session, one step per stage with what a later stage reads held in a field, so no stage reaches into another through a captured local
    private sealed class SessionLaunch(ParsedArgs args, string home, GlyphSet glyphs, long launchedAt,
        bool bare = false,   //true runs the steps a prefix needs and writes nothing, to the home, the screen or the environment
        TerminalFacts? terminal = null) : IDisposable
    {
        //read once when the launch starts, so a toggle answers from the process gatto was started as
        private readonly TerminalFacts _terminal = terminal ?? TerminalDefault ?? TerminalFacts.Read();

        //a bare run says nothing, its caller owns the screen and reads a failure as no prefix
        private TextWriter err => bare ? TextWriter.Null : Console.Error;

        //the prefix a session in this home sends, built by the launch's own steps in the launch's order, so the two cannot drift
        internal Gatto.Roles.Audition.SessionPrefix? Prefix()
        {
            if (LoadHome() is not null) return null;
            Begin();
            LoadExtensions();
            //a prefix sends nothing and refuses nothing, so it neither logs in nor reads a live list
            if (ResolveEndpointName() is not null) return null;
            if (ResolveLaunch() is not null) return null;
            RegisterTools();
            hooks = new HookBus(state.Armed) { Trace = trace };
            BuildClient();
            if (CommitExtensions() is not null) return null;
            tools.Register(NewRunAgent());
            return new Gatto.Roles.Audition.SessionPrefix(state.Comp.SystemText, tools.Specs());
        }

        private GattoConfig config = null!;   //the values in force, the home's with the project's laid over them
        private ProjectSettings? project;
        private string? projectNotRead;   //the line for a project's file that could not be read, held until there is a sink to say it
        private long homeTicks, shippedTicks, probeTicks;
        private string rolesDir = "", modelsDir = "", cwd = "", launchRole = "";
        private string? continueById, goneFolder, sessionModel, continuePath, resumeLine, resumedFrom;
        private bool folderGone, memoryOn, serverAlreadyUp, servedInSession;
        private List<(string Extension, string Line)> policyLines = [];
        private List<(string Extension, Func<ContextRequest, string?> Provider)> contextProviders = [];
        private List<string> launchWarnings = [];
        private bool sessionOpened;   //once set, the face says the carried warnings and the launch never prints them
        private Gatto.Core.WarningSink warn = null!;
        private Gatto.Core.Aside? updateNotice;   //this launch's update note, null when it rests or nothing is newer
        private Action? updateCounted;   //writes the note's count, run by the session at the first typed line
        private IUserPrompter? prompter;
        private bool canAsk;
        private SessionStore sessions = null!;
        private Gatto.Core.Trace trace = null!;
        private Gatto.Core.Span launchSpan;
        private Action<string> extDiag = null!;
        private Gatto.Core.Web.CitationLedger ledger = null!;
        private CitationGate citationGate = null!;
        private IReadOnlyList<LoadedExtension> loadedExtensions = [];
        private IReadOnlyList<string> turnedOffAtLaunch = [];
        private IReadOnlyList<LoadedExtension> committedExtensions = [];
        //every source discovery found, in its order, and what became of each, read by the /extensions panel
        private readonly ExtensionLedger extLedger = new();
        private Dictionary<string, EndpointConfig> endpoints = null!;
        private LaunchState state = null!;
        private string? launchEndpoint, launchEndpointName;
        private ModelCatalogue? catalogue;
        private bool launchLoggedIn;   //the launch ran one device login, and a second one in the same launch is never offered
        private const int CatalogueLoggedOut = -1;   //the read's third answer beside read and an exit code, failed and the login now gone
        private LaunchRoleResult picked = null!;
        private Theme? earlyTheme;
        private bool earlyThemeResolved;
        private RoleResolution launchRes = null!;
        private PiggybackSeam? piggyback;
        private ToolRegistry tools = null!;
        private HookBus hooks = null!;
        private ThemeMode themeMode = ThemeMode.Dark;
        private Theme? launchTheme;
        private IPermissionPrompter? permPrompter;
        private IWizardPrompter? launchAsker;
        private InputPump? pump;
        private InputDeafnessWatchdog? deafWatch;
        private ChromeHandle? chrome;
        private TurnAbortHandle? turnAbort;
        private IListPicker replPicker = null!;
        private TimeSpan probeDeadline;
        private HttpClient probeHttp = null!;
        private long? servedBytes;
        private (string, CliInk)[]? servedLine;
        //the model another server holds at the launch's address, set aside because the launch named its own, or null
        private string? rival;
        private Gatto.Core.Sandbox.SandboxState? sandbox;
        private string? sandboxLine, residueLine;
        private IToolContext toolCtx = null!;
        private PermissionStore permissions = null!;
        private WildState wildState = null!;
        private PermissionGate gate = null!;
        private OpenAiCompatClient client = null!;
        private UsageMeter usageMeter = null!;
        private Gatto.Core.Commands.CommandRegistry commands = null!;
        private IReadOnlyList<(LoadedExtension Extension, string Name, bool ReadClass)> committedExt = [];
        private Action<string>?[] subagentProgress = [];
        //the REPL's served-name setter once it exists, a holder since the client is built before it
        private readonly Action<string, string>?[] servedSink = new Action<string, string>?[1];
        private readonly Action<bool>?[] loginWaitSink = new Action<bool>?[1];   //the REPL's login wait once it exists, a login before it has no ticker to stop
        private AgentLoop loop = null!;
        private Conversation convo = null!;

        //the steps in the order the launch has always run them, each refusal an exit code and every other step falling through to the next
        public async Task<int> RunAsync()
        {
            try { return await LaunchAsync(); }
            finally
            {
                //a launch that ends before its session opens prints what it carried, so no warning is lost with the banner that never came
                if (!sessionOpened) foreach (var m in launchWarnings) Console.Error.WriteLine($"! {m}");
            }
        }

        private async Task<int> LaunchAsync()
        {
            if (LoadHome() is { } homeExit) return homeExit;
            Begin();
            if (ResolveContinue() is { } continueExit) return continueExit;
            LoadExtensions();
            if (ResolveEndpointName() is { } nameExit) return nameExit;
            if (await LoginAsync() is { } loginExit) return loginExit;
            var read = await ReadCatalogueAsync(mayLogIn: true);
            if (read == CatalogueLoggedOut)
            {
                if (await LoginAsync() is { } againExit) return againExit;
                read = await ReadCatalogueAsync(mayLogIn: false);
            }
            if (read is { } catalogueExit) return catalogueExit;
            if (ResolveLaunch() is { } roleExit) return roleExit;
            RegisterTools();
            BuildPrompters();
            if (await ProbeLaunchAsync() is { } probeExit) return probeExit;
            if (await StartServerAsync() is { } startExit) return startExit;
            await StartSandboxAsync();
            BuildClient();
            await CheckWindowAsync();
            await ReadServedWindowAsync();
            if (CommitExtensions() is { } commitExit) return commitExit;
            BuildLoop();
            if (args.Prompt is null) { state.WarnSeatTools(); state.WarnWriteDirShell(); }   //run_agent registers inside BuildLoop, so only here is the registry whole
            Resume();
            return args.Prompt is { } prompt ? await RunOneShotAsync(prompt) : await RunReplAsync();
        }

        //the sandbox lives as long as the launch, so its labels come off when the session ends
        public void Dispose()
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) sandbox?.Dispose();
        }

        private int? LoadHome()
        {
            var startedIn = Environment.CurrentDirectory;
            //the home's file is read before anything is created, so a launch that dies on a fault in it leaves the home untouched
            var homeFrom = Stopwatch.GetTimestamp();
            try { config = GattoConfig.Load(home); }
            catch (GattoConfigException ex) { err.WriteLine(ex.Message); return 2; }

            if (!bare) GattoHome.EnsureInitialized(home);
            homeTicks = Stopwatch.GetTimestamp() - homeFrom;
            rolesDir = Path.Combine(home, "roles");
            modelsDir = Path.Combine(home, "models");
            //shipped files are written before anything reads them, a user edit survives, and a write failure warns rather than aborting the launch
            var shippedFrom = Stopwatch.GetTimestamp();
            if (!bare) ShippedExtensions.EnsureHome(home, (area, why) => err.WriteLine($"! {area}: {why}"));
            shippedTicks = Stopwatch.GetTimestamp() - shippedFrom;

            //an id names the session's folder, so the process moves there first and every read below takes that folder
            continueById = null;
            //the folder is gone, and goneFolder names it, or null when the record holds no folder at all
            folderGone = false;
            goneFolder = null;
            if (args.Continue && args.ContinueId is { } earlyId)
            {
                try { continueById = SessionStore.ResolvePathById(home, earlyId); }
                catch (GattoConfigException ex) { err.WriteLine(ex.Message); return 2; }
                var storedFolder = SessionStore.CwdOf(continueById);
                if (storedFolder is not null && Directory.Exists(storedFolder)) Environment.CurrentDirectory = storedFolder;
                else { folderGone = true; goneFolder = storedFolder; }
            }

            cwd = Environment.CurrentDirectory;
            if (bare) return null;   //a bare launch prices the home alone
            try { project = ProjectSettings.Read(cwd, home, out projectNotRead, path => PathWords.Of(path, cwd, startedIn)); }
            //the message quotes the file, which a stranger may have written
            catch (GattoConfigException ex) { err.WriteLine(TermText.Sanitize(ex.Message)); return 2; }
            if (project is null) return null;
            config = project.Over(config);
            glyphs = CommandBanner.GlyphsForSetting(config.Glyphs);
            return null;
        }

        //the file a --continue resumes, found once, so the endpoint, the prompt and the transcript come from the same one
        private int? ResolveContinue()
        {
            continuePath = args.Continue ? continueById ?? sessions.LatestPathForCwd() : null;
            if (continuePath is null)
            {
                if (!args.Continue) return null;
                //nothing to resume is a usage error, a fresh session in its place would read as the resume the user asked for
                Console.Error.WriteLine("--continue: no saved session in this folder");
                return 2;
            }
            //a resume is the same session, adopted before anything composes, so every prompt of the launch and its shell children carry the resumed identity
            if (SessionStore.IdentityOf(continuePath) is { } resumed) sessions.Adopt(resumed, continuePath);
            return null;
        }

        private void Begin()
        {
            memoryOn = config.MemoryEnabled;
            //the session's -m, seeded at launch and moved by every switch, so ResolveRole reads it rather than the stale args.Model
            sessionModel = args.Model;

            //two lists, filled at the extension commit below and read through these references by every composition the launch state makes
            policyLines = new List<(string Extension, string Line)>();
            contextProviders = [];

            //the lines said after the banner, the sink's own only when the alt screen will cover what stderr printed
            launchWarnings = new List<string>();
            var carryWarnings = args.Prompt is null && Gatto.Repl.Repl.RichFace(TermCaps.Detect(), config.AltScreen);
            //stderr until the rich loop rebinds it to a system line, so a mid-session diagnostic never corrupts the alt-screen frame
            warn = new Gatto.Core.WarningSink(bare ? _ => { } : LaunchSink(launchWarnings, carryWarnings));
            if (projectNotRead is not null) warn.Warn(TermText.Sanitize(projectNotRead));
            //null until the prompters are built below, so an extension that asks at load time gets the no-interactive-input error
            prompter = null;
            //whether the prompters will hold someone to ask, decided before the extensions load and read again by the prompter build. a rich face needs stdin attached, so this holds there too
            canAsk = bare || (args.Prompt is null && (AttachedInputOverride.Value || !Console.IsInputRedirected));   //a bare launch prices the interactive session's prefix
            sessions = new SessionStore(home, cwd);
            //read once here like the wire log, and handed down, so nothing below reads the environment for it
            trace = !bare && (TraceOverride.Value || Environment.GetEnvironmentVariable("GATTO_TRACE") == "1")
                ? new Gatto.Core.Trace(launchedAt, DateTimeOffset.Now - Stopwatch.GetElapsedTime(launchedAt),
                    () => sessions.CurrentPath is { } tp ? SessionFiles.Sidecar(tp, SessionFiles.Trace) : null,
                    () => sessions.Identity.IdText,
                    GattoVersion.Build is { Length: > 0 } sha ? $"{GattoVersion.String}+{sha}" : GattoVersion.String,
                    Environment.ProcessId)
                : Gatto.Core.Trace.Off;
            sessions.Trace = trace;
            launchSpan = trace.OpenFrom(Gatto.Core.Trace.Launch, launchedAt);
            probeTicks = 0;
        }

        private void LoadExtensions()
        {
            //loaded before the role resolves, since an extension can contribute the endpoint the launch names. a throwing script fails that extension alone
            var extensionsDir = Path.Combine(home, "extensions");
            extDiag = m => warn.Warn($"extension: {m}");
            //the configured searxng origin is the only SSRF exemption config can grant, exactly that scheme, host and port
            var allowedOrigins = config.Search.SearxngUrl is { } sxUrl
                ? new[] { UrlGuard.Origin(new Uri(sxUrl)) }
                : null;
            (var extApi, ledger, _) = ExtensionHost.BuildApi(   //scripts get the guarded fetch and this session's citation ledger, which stays in memory until the session file exists
                home, cwd,
                ledgerPath: () => sessions.CurrentPath is { } sp ? SessionFiles.Sidecar(sp, SessionFiles.Ledger) : null,
                prompter: () => prompter,
                canAsk: canAsk,
                log: extDiag,
                configSection: CoreReader(config.Raw),
                allowedOrigins: allowedOrigins,
                session: LiveSeat);
            //every name a built-in registers below, so an extension that would collide is skipped here and never lends the launch its endpoint
            var reservedTools = new List<string>
            {
                new ReadFileTool().Name, new WriteFileTool().Name, new EditFileTool().Name,
                new GlobTool().Name, new GrepTool().Name, new ShellTool().Name, "run_agent",
            };
            if (memoryOn) reservedTools.AddRange(new[] { "memory_write", "recall_memory" });
            var off = (config.ExtensionsOff ?? []).ToHashSet(StringComparer.Ordinal);
            //the user's yes is resolved here, before any source runs, since a source can lend the launch its endpoint
            var acceptance = ExtensionAcceptance.Resolve(home, off, AcceptAsker(), m => warn.Warn(m));
            turnedOffAtLaunch = acceptance.TurnedOff;
            off.UnionWith(turnedOffAtLaunch);
            loadedExtensions = ExtensionHost.Survivors(
                ExtensionHost.LoadAll(extensionsDir, extApi, extDiag, off, extLedger, writeCache: !bare, accepts: acceptance.Accepts, sharedCache: CompiledDefault), reservedTools, config.Endpoints.Keys, extDiag, extLedger);
            //the table every resolution reads: the endpoints of gatto.json plus the ones the surviving extensions contributed
            endpoints = new Dictionary<string, EndpointConfig>(config.Endpoints, StringComparer.Ordinal);
            foreach (var ext in loadedExtensions)
                foreach (var (epName, epConfig) in ext.Registrations.Endpoints)
                    endpoints[epName] = epConfig with { Owner = ext.Name };   //the host stamps the owner, a script has no word in it
        }

        //the session and its seat as they are now, null until a role is resolved and for a prefix that belongs to no session
        private SessionSeat? LiveSeat()
        {
            if (bare || state is not { Role: not null }) return null;
            var live = sessions.Identity;
            return new SessionSeat(live.Id, live.Start, SeatName.Of(state.ModelString, state.Role.Name));
        }

        //the launch's own question, asked before any prompter exists. null where nobody can answer: a bare launch, -p, a pipe, a parent gatto, a console not attached both ways
        private Func<ExtensionSource, bool, ExtensionAcceptance.Answer>? AcceptAsker()
        {
            if (bare || args.Prompt is not null || _terminal.Refuses) return null;
            if (AcceptAskOverride.Value is { } scripted) return scripted;
            if (Console.IsInputRedirected || Console.IsOutputRedirected) return null;
            var ask = UninstallConsent.Prompter(EarlyLaunchTheme(), new ConsoleSurface(), new ConsoleKeySource(), glyphs, ExtensionAcceptance.Footer);
            return (src, changed) => ExtensionAcceptance.Of(ask(ExtensionAcceptance.Question(src, changed), ExtensionAcceptance.Options));
        }

        //the endpoint the launch will resolve, named before any role is resolved, so a login and a live list run for the endpoint the session lands on
        private int? ResolveEndpointName()
        {
            //a continue with no -e goes back to the endpoint the session was recorded on, and on a cloud endpoint with no -m to its model. a record with no endpoint is from before the field and changes nothing
            launchEndpoint = args.Endpoint;
            if (continuePath is { } resumePath
                && SessionStore.LoadBaseline(resumePath) is { Endpoint: { } recordedOn } recorded)
            {
                if (!endpoints.ContainsKey(recordedOn))
                {
                    err.WriteLine($"this session was recorded on endpoint '{recordedOn}', which no longer exists. Endpoints: {string.Join(", ", endpoints.Keys.OrderBy(k => k, StringComparer.Ordinal))}");
                    return 2;
                }
                launchEndpoint ??= recordedOn;
                if (launchEndpoint == recordedOn && recordedOn != "local") sessionModel ??= recorded.Model;
            }

            picked = LaunchRole.Resolve(args.Role, config.DefaultRole, RoleFile.ListNames(rolesDir), name =>
            {
                try { RoleFile.Load(rolesDir, name); return null; }
                catch (GattoConfigException ex) { return ex; }
            });
            if (picked.Refusal is { } refusal)
            {
                if (picked.BrokenMessage is { } broken) err.WriteLine(broken);   //a typed broken role whose fallback names no file says both
                err.WriteLine(refusal);
                return 2;
            }
            //the role the launch will resolve, the fallback past a broken pick included, so the two names cannot part
            try { launchEndpointName = LaunchState.EndpointNameFor(launchEndpoint, RoleFile.IsDefault(picked.Role) ? RoleFile.Default : RoleFile.Load(rolesDir, picked.Role), config); }
            catch (GattoConfigException) { launchEndpointName = null; }   //the role's own resolution below refuses it with its message
            return null;
        }

        //an endpoint with a login and no usable secret runs the handshake before anything resolves, its rows printed as launch rows, and -p refuses for it
        private async Task<int?> LoginAsync()
        {
            if (launchEndpointName is not { } name || !endpoints.TryGetValue(name, out var ep) || ep.Login is not { } login) return null;
            if (args.Prompt is not null)
            {
                try { if (LoggedInOrLocked(ep)) return null; }
                catch (KeyringException ex) { err.WriteLine($"endpoint {name}: {TermText.Sanitize(ex.Message)}"); return 2; }
                err.WriteLine($"endpoint {name}: not logged in; run gatto -e {name} and log in once");
                return 2;
            }
            CliSurface? surface = null;   //made by the first row, since a launch already logged in says nothing and asks the terminal nothing
            void Say(string row) => (surface ??= new CliSurface(Console.Out, EarlyLaunchTheme(), glyphs)).Say($"{name}: {row}");
            var screen = new LoginScreen(Say, url => BrowserOpen.Open(url, Say));
            var owned = LoginCancelOverride.Value is null ? new CancellationTokenSource() : null;
            var cancel = LoginCancelOverride.Value ?? owned!;
            ConsoleCancelEventHandler onCtrlC = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += onCtrlC;
            try
            {
                if (await KeyringWait(name, () => LoggedInOrLocked(ep), cancel)) return null;
                launchLoggedIn = true;
                //a code is shown only once the keyring proved it can keep what the code brings
                await KeyringWait(name, () => { LoginSeal.Ready(); return true; }, cancel);
                var label = await WithEsc(RunLogin(login, screen, cancel.Token), cancel);
                if (label is null) { Say(NoLabel(name)); return 2; }
                Say("logged in as " + label);
                return null;
            }
            catch (OperationCanceledException) { Say("login cancelled"); return 2; }
            catch (Exception ex) { Say(TermText.Sanitize(ex.Message)); return 2; }
            finally
            {
                Console.CancelKeyPress -= onCtrlC;
                owned?.Dispose();
            }
        }

        //a keyring that did not open says nothing about the login, so it leaves here and no new code is asked for
        private static bool LoggedInOrLocked(EndpointConfig ep)
        {
            try { return ep.LoggedIn?.Invoke() == true; }
            catch (KeyringException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return false; }
        }

        //the keyring may open a window for its password, so a wait a person would notice is drawn with its clock, and Esc leaves it
        private async Task<T> KeyringWait<T>(string name, Func<T> ask, CancellationTokenSource cancel)
        {
            if (!LoginSeal.AsksAPerson) return ask();
            KeyringSeal.Until.Value = cancel.Token;
            var work = Task.Run(ask);
            if (await Task.WhenAny(work, Task.Delay(KeyringQuiet)) == work) return await work;
            var theme = EarlyLaunchTheme();
            using var line = new TickLine(Console.Out, theme is not null, theme is null ? null : text => theme.Paint(text, Theme.Dim));
            var from = Stopwatch.GetTimestamp();
            var shown = "";
            string Row(string clock) => $"{name}: {KeyringWaitWords}{clock} {glyphs.Dot} Esc to cancel";
            if (!line.Rich) line.Note(Row(""));
            return await WithEsc(work, cancel, () =>
            {
                var row = Row($" {glyphs.Dot} {Gatto.Core.ElapsedText.Of(KeyringQuiet + Stopwatch.GetElapsedTime(from))}");
                if (row == shown) return;
                line.Live(shown = row);
            });
        }

        private const string KeyringWaitWords = "waiting for your keyring to be unlocked";

        //long enough that an open keyring never flashes the row
        private static readonly TimeSpan KeyringQuiet = TimeSpan.FromMilliseconds(800);

        private static ISecretSeal LoginSeal => LoginSealOverride.Value ?? LoginSealDefault ?? SecretSeal.ForThisOs();

        //the launch's reading of the login, extension code where a check that fails is a secret that is not usable
        private static bool LoggedInNow(EndpointConfig ep)
        {
            try { return ep.LoggedIn?.Invoke() == true; }
            catch (Exception) { return false; }
        }

        //the handshake inside a session, its rows on the warn sink, which the rich face draws as system rows
        private async Task<string> SessionLoginAsync(Func<LoginScreen, CancellationToken, Task<string>> login, string name, CancellationToken ct)
        {
            void Say(string row) => warn.Warn($"{name}: {row}");
            KeyringSeal.Until.Value = ct;
            var ready = Task.Run(LoginSeal.Ready, ct);
            if (await Task.WhenAny(ready, Task.Delay(KeyringQuiet, ct)) != ready) Say($"{KeyringWaitWords} {glyphs.Dot} Esc to cancel");
            await ready;
            return await RunLogin(login, new LoginScreen(Say, url => BrowserOpen.Open(url, Say)), ct)
                ?? throw new InvalidOperationException(NoLabel(name));
        }

        //the live model list, read once under the header bound on a row with its timer, and a failed read falls back to the declared list with one warning
        private async Task<int?> ReadCatalogueAsync(bool mayLogIn)
        {
            catalogue = null;
            if (launchEndpointName is not { } name || !endpoints.TryGetValue(name, out var ep) || ep.Catalogue is not { } read) return null;
            var theme = args.Prompt is null ? EarlyLaunchTheme() : null;
            using var line = args.Prompt is null ? new TickLine(Console.Out, theme is not null, blankBeforeFirst: true) : null;
            var work = Task.Run(() => read(CancellationToken.None)).WaitAsync(EndpointAuth.HeaderBound);
            if (line is not null)
            {
                var words = $"{name}: reading the model list{glyphs.Ellipsis}";
                var from = Stopwatch.GetTimestamp();
                var frame = 0;
                //a host that cannot repaint gets the words once, committed, so the wait is never silent
                if (!line.Rich) line.Note(words);
                while (line.Rich && !work.IsCompleted)
                {
                    line.LivePainted(LoadingRow.Render(words, Stopwatch.GetElapsedTime(from), glyphs, theme, frame++), glyphs);
                    await Task.WhenAny(work, Task.Delay(ResidueFrame));
                }
                line.Finish();
            }
            string reason;
            try
            {
                var got = await work;
                if (got?.Entries is not { Count: > 0 } entries) reason = "it returned no models";
                else if (entries.Any(x => string.IsNullOrWhiteSpace(x.Id) || x.Id.Any(char.IsControl))) reason = "it returned a model name gatto cannot show";
                else if (entries.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != entries.Count) reason = "it listed a model twice";
                else
                {
                    catalogue = got;
                    return null;
                }
            }
            catch (TimeoutException) { reason = "it did not answer in time"; }
            catch (Exception ex) { reason = TermText.Sanitize(ex.Message); }
            //a read that dropped a dead login asks for one, once per launch, so a fresh login whose tokens fail at once falls back
            if (mayLogIn && !launchLoggedIn && ep.Login is not null && !LoggedInNow(ep)) return CatalogueLoggedOut;
            if (ep.Models is { Count: > 0 })
            {
                warn.Warn($"{name}: the model list could not be read ({reason}); using the list the extension declares");
                return null;
            }
            err.WriteLine($"endpoint {name}: no model list could be read and the extension declares none ({reason})");
            return 2;
        }

        //the wait ends on Esc whatever the script does, read by a poll since the cancel key event never sees it, and only while a person holds the console
        private static async Task<T> WithEsc<T>(Task<T> running, CancellationTokenSource cancel, Action? tick = null)
        {
            while (!running.IsCompleted)
            {
                tick?.Invoke();
                await Task.WhenAny(running, Task.Delay(EscPoll));
                try
                {
                    if (Console.IsInputRedirected) continue;
                    while (Console.KeyAvailable)
                        if (Console.ReadKey(intercept: true).Key == ConsoleKey.Escape) cancel.Cancel();
                }
                catch (InvalidOperationException) { }   //no console to read, the cancel key and the token remain
            }
            return await running;
        }

        private static readonly TimeSpan EscPoll = TimeSpan.FromMilliseconds(50);

        //the rows before the prompters exist, decided once and reused by them, so the background query runs once and only when a row needs it
        private Theme? EarlyLaunchTheme()
        {
            if (earlyThemeResolved) return earlyTheme;
            earlyThemeResolved = true;
            if (args.Prompt is not null || !Gatto.Repl.Repl.IsRichTerminal()) return null;
            themeMode = Theme.ResolveMode(config.Theme, true, TermCaps.QueryBackgroundColor);
            return earlyTheme = new Theme(TermCaps.Detect(), themeMode);
        }

        private int? ResolveLaunch()
        {
            //one instance holds what the launch resolves and every switch moves, so no switch reads a copy another switch left behind
            state = new LaunchState(args, config, home, cwd, rolesDir, modelsDir, endpoints, launchEndpoint, sessionModel, warn, memoryOn, policyLines, glyphs, bare,
                sessionOf: bare ? () => null : () => sessions.Identity,   //the prefix a check prices belongs to no session, so a bare launch names none
                catalogue: catalogue, catalogueFor: launchEndpointName, contextProviders: contextProviders, profile: ProfileDefault);
            foreach (var name in turnedOffAtLaunch) state.Armed.Set(name, false);   //a no at the launch's question is off for this session too

            launchRole = picked.Role;
            string? brokenName = picked.BrokenName, brokenMessage = picked.BrokenMessage;
            var roleFiles = state.ReadRoleFiles(brokenName);   //read before the prompt is composed, since it says whether this home has a guide
            try { launchRes = state.ResolveRole(launchRole, roleFiles.Files); }
            catch (GattoConfigException ex)
            {
                //a fallback that fails too leaves nothing to run, so both messages go out
                if (brokenMessage is not null) err.WriteLine(brokenMessage);
                err.WriteLine(ex.Message);
                return 2;
            }
            if (brokenMessage is not null) warn.Warn(brokenMessage + $", running {launchRole} instead");
            //read here and at each /role, so a file added mid-session reaches run_agent at the next /role
            state.HoldRoleFiles(roleFiles);
            //a file cannot take the name of the seat with no role, so the launch says once that it is not loaded
            if (RoleFile.DefaultFileOnDisk(rolesDir) is { } shadow) warn.Warn($"role 'default' is gatto with no role, so {Path.Combine("roles", shadow)} is not loaded");
            //a session continues on the endpoint it was recorded on, checked before anything starts. a record with no endpoint is from before the field and gets no check
            if (continuePath is { } recordedPath
                && SessionStore.LoadBaseline(recordedPath)?.Endpoint is { } recordedEndpoint
                && recordedEndpoint != launchRes.EndpointName)
            {
                err.WriteLine(endpoints.ContainsKey(recordedEndpoint)
                    ? $"this session was recorded on endpoint '{recordedEndpoint}' and -e names '{launchRes.EndpointName}'. Leave -e out, or give -e {recordedEndpoint}, to continue it"
                    : $"this session was recorded on endpoint '{recordedEndpoint}', which no longer exists. Endpoints: {string.Join(", ", endpoints.Keys.OrderBy(k => k, StringComparer.Ordinal))}");
                return 2;
            }

            Adopt(launchRes);
            //both halves of memory consent in one nullable, so with memory off nothing banks and nothing reads
            piggyback = memoryOn
                ? new(Bank: cands => MemoryPiggyback.BankCandidates(MemoryDir.FindProjectRoot(cwd), cands),
                      ComposeIndex: () => MemoryIndex.Compose(MemoryDir.FindProjectRoot(cwd), state.MemoryBudget(state.Model)))   //read at call time, since /role and /model reassign model and the budget follows it
                : null;

            //the base URL the client below is built for, /role refuses any switch that resolves to another one
            state.LaunchBaseUrl = state.Endpoint.BaseUrl;
            //a cloud endpoint is no llama-server, so nothing below sends it a /props probe
            state.Cloud = CloudEndpoint.Is(state.Endpoint);
            return null;
        }

        //run for the launch resolution and again when the launch arms the model a server already holds
        private void Adopt(RoleResolution r)
        {
            state.Role = r.Role;
            state.Model = r.Model;
            state.Endpoint = r.Endpoint;
            state.EndpointName = r.EndpointName;
            state.ModelString = r.ModelString;
            //the prompt the session holds, which a switch compares its own against
            state.Commit(r.Comp, r.Skills);
            //the launch and every committed switch write the three shell variables through the one helper, and a refused switch never reaches it
            state.AdoptEnvironment();
        }

        private void RegisterTools()
        {
            tools = state.Tools;
            tools.Register(new ReadFileTool());
            tools.Register(new WriteFileTool());
            tools.Register(new EditFileTool());
            tools.Register(new GlobTool());
            tools.Register(new GrepTool());
            tools.Register(new ShellTool());
            state.ArmSeatTools(state.Role);
            //the memory tools go on the main registry only, and subagents build their own list without them
            if (memoryOn)
            {
                tools.Register(new MemoryWriteTool(() => state.MemoryBudget(state.Model)));   //a closure over model, so after a /model the advisory and the prefix load read the same budget
                tools.Register(new RecallMemoryTool());
            }
        }

        private void BuildPrompters()
        {
            hooks = new HookBus(state.Armed) { Trace = trace };
            hooks.OnHandlerError += (evt, ex) => warn.Warn($"hook error ({evt}): {ex.Message}");
            //the theme is resolved on the interactive REPL path only, so a -p run stays byte-pure and never sends the background query
            var modeResolved = earlyTheme is not null;
            if (!modeResolved) themeMode = ThemeMode.Dark;
            //hoisted so the launch notices render through the themed layer, and the prompters share it so the background probe runs once
            launchTheme = null;

            //the launch asker must be pump-less, the pump's reader thread does not exist until Repl.RunRichAsync starts it
            launchAsker = null;
            pump = null;
            deafWatch = null;
            //one late-bound bridge from the prompters to the chrome, built only on the rich path and armed once the loop owns the screen
            chrome = null;
            //armed by the rich loop and a no-op until then, the plain path has no Esc key to wire it to
            turnAbort = null;
            //built alongside the prompters so the rich picker shares their surface, pump and chrome, and the -p branch assigns it only for definite assignment
            if (args.Prompt is not null)
            {
                //the -p flag nulls them even when a console is attached
                permPrompter = null;   //a -p run nulls both prompters even with a TTY attached, so ask_user and an unapproved tool end in an error instead of a hang
                prompter = null;
                replPicker = new PlainListPicker(Console.Out, glyphs);
            }
            else
            {
                var rich = Gatto.Repl.Repl.IsRichTerminal();   //the test Repl.RunAsync uses, so the permission prompt matches the turn output around it
                if (!modeResolved)
                    themeMode = Theme.ResolveMode(config.Theme, rich, TermCaps.QueryBackgroundColor);
                if (rich)
                {
                    //with mouse capture on the pump reads the native console source, with it off the plain key source
                    var mouseEnabled = config.Mouse && config.AltScreen;
                    IInputSource source = mouseEnabled
                        ? new ConsoleInputSource(ConsoleNatives.Reader())
                        : ConsoleNatives.Keys();
                    pump = new InputPump(source);
                    deafWatch = InputDeafnessWatchdog.For(source, Console.IsInputRedirected, () => ConsoleNatives.Writer());
                    chrome = new ChromeHandle();
                    turnAbort = new TurnAbortHandle();
                    var promptSurface = new ConsoleSurface();
                    var theme = new Theme(TermCaps.Detect(), themeMode);
                    if (state.Role.ParsedTint() is { } launchTint) theme.SetRoleTint(state.Role.Name, launchTint.Dark, launchTint.Light);   //the prompters paint with this theme, told before their first row
                    launchTheme = theme;
                    //the configured chain by its raw names, so the title matches the gloss on the result row
                    permPrompter = new RichPermissionPrompter(
                        promptSurface, theme, new ConsoleKeySource(), pump, chrome, config.DenyReason,
                        webSearchProvider: PromptTitles.SearchChain(config.Search.Providers),
                        abort: turnAbort, warn: warn, glyphs: glyphs);
                    prompter = new RichPrompter(
                        promptSurface, theme, new ConsoleKeySource(), pump, chrome, abort: turnAbort,
                        glyphs: glyphs);
                    //no pump here, nothing else is reading the console at that moment
                    launchAsker = new RichPrompter(
                        promptSurface, theme, new ConsoleKeySource(), pump: null, chrome, abort: turnAbort,
                        glyphs: glyphs);
                    //the picker's fail-safe arm must be audible, and on the rich path the system row replaces a stderr write that would corrupt the frame
                    replPicker = new RichListPicker(promptSurface, theme, new ConsoleKeySource(), pump, chrome, warn,
                        glyphs);
                }
                else
                {
                    permPrompter = new PlainPermissionPrompter(config.DenyReason, PromptTitles.SearchChain(config.Search.Providers));
                    prompter = canAsk ? new ConsolePrompter() : null;
                    //the plain prompter is already pump-less, so the launch ask reuses it
                    launchAsker = prompter as IWizardPrompter;
                    replPicker = new PlainListPicker(Console.Out, glyphs);
                }
            }
            //a launch no person holds the terminal of asks nobody, so a tool call that needs a yes gets the gate's own refusal
            if (_terminal.Refuses) permPrompter = null;
        }

        private async Task<int?> ProbeLaunchAsync()
        {
            //each probe holds a 2 second deadline of its own unless a test scoped a longer one
            probeDeadline = ProbeDeadlineOverride.Value ?? TimeSpan.FromSeconds(2);
            //a separate client for the probes, untimed like every client, its connect bounded by the same deadline
            probeHttp = new HttpClient(new SocketsHttpHandler { ConnectTimeout = probeDeadline })
                { Timeout = Timeout.InfiniteTimeSpan };

            //the launch probe, a bare launch arms the shelf model the server holds, before the client, the window and the thinking are built from the default
            serverAlreadyUp = false;
            servedBytes = null;
            servedLine = null;
            servedInSession = false;
            rival = null;
            if (state.ServedHere() && state.Model is not null && state.LaunchBaseUrl is not null)   //a one-shot probes too, since it is one bounded read and never a start
            {
                var manager = ManagerFor(home, ServeCommand.ServerBinaryFor(state.Model, config));
                //a resumed session and a role with no model line name nothing, so they may adopt the one server up
                var named = args.Model is not null || (!args.Continue && state.RoleNamesModel(launchRole));
                var pick = LaunchPick.Decide(named, state.Model.Id, manager.Running());
                var adopted = false;
                if (pick.Port is int pickedPort && pick.Model != state.Model.Id)
                {
                    //the one other server up is armed at its record's port, and a profile that does not resolve leaves the launch as it was
                    var before = state.LaunchBaseUrl;
                    state.LaunchBaseUrl = $"http://127.0.0.1:{pickedPort}";
                    if (state.ResolveServed(launchRole, pick.Model) is { } adoptedRes) { Adopt(adoptedRes); adopted = true; }
                    else state.LaunchBaseUrl = before;
                }

                //a loading server of ours answers nothing, so wait for the picked model's own on a live line first. -p keeps stdout for the model and reads it as unanswered
                if (args.Prompt is null && pick.Port is not null && pick.Model == state.Model.Id)
                {
                    using var loadingLine = new TickLine(Console.Out, launchTheme is not null, blankBeforeFirst: true);
                    await ServerStart.AwaitOursLoadingAsync(manager, state.Model.Id,
                        Gatto.Roles.Audition.AuditionRunner.ReadyBudget,
                        LoadingLine.Over(loadingLine, glyphs, launchTheme), id => SizeWordsOnDiskOrNull(home, id),
                        CancellationToken.None);
                }
                var loadedFrom = Stopwatch.GetTimestamp();
                var launchLoaded = await ServeProbe.ProbeAsync(probeHttp, state.LaunchBaseUrl, CancellationToken.None, state.Endpoint.ApiKey, probeDeadline);   //the chat client's own key, since /props sits behind the server's api key and a keyed server would read as unknown
                probeTicks += Stopwatch.GetTimestamp() - loadedFrom;
                //computed once, so the set-aside answer and the arm cannot end up describing two different servers
                var launchMismatch = ModelSwitch.DescribeProbe(state.Model, launchLoaded, modelsDir);
                if (pick.IgnoreOthers)
                {
                    //a rival of ours still loading answers nothing yet, so its record names it before the probe can
                    rival = ServeCommand.PortOf(state.LaunchBaseUrl) is int launchPort && manager.OnPort(launchPort) is { } onLaunch
                        && onLaunch.Model != state.Model.Id ? onLaunch.Model
                        : launchMismatch?.Name;
                    if (launchMismatch is not null) { launchLoaded = null; launchMismatch = null; }
                }
                state.LaunchServing = new ServingProbe(launchLoaded?.NCtx, launchLoaded?.Capability ?? ThinkCapability.None, launchLoaded?.Vision);

                if (launchLoaded is not null)
                {
                    serverAlreadyUp = true;
                    servedBytes = Gatto.Core.Acquire.ModelDiscovery.SetBytesOrNull(launchLoaded.ModelPath);   //the exit hint's size, read off the served file
                    var port = new Uri(state.LaunchBaseUrl).Port;
                    var defaultId = state.Model.Id;
                    var unnamed = Model.MatchesLoaded(state.Model, launchLoaded) is null;
                    //an unclaimed file or a model on another port has no profile to arm here, so the default stays and the line says what the server holds
                    servedLine = unnamed ? ServeNotice.UsingNoFile(defaultId, port)
                        : launchMismatch is not { } held ? ServeNotice.Using(defaultId, port)
                        : !held.OnTheShelf ? ServeNotice.UsingOffShelf(defaultId, port, held.Name)
                        : state.ResolveServed(launchRole, held.Name) is { } servedRes ? Arm(servedRes, port)
                        : ServeNotice.UsingOtherPort(defaultId, port, held.Name);
                    //the launch screen goes unread once a server is up, so anything other than the default being served is said inside the session
                    servedInSession = unnamed || launchMismatch is not null || adopted;
                }
            }
            return null;
        }

        //the claimed model's resolution replaces the default's before anything is built from it
        private (string, CliInk)[] Arm(RoleResolution res, int port)
        {
            Adopt(res);
            return ServeNotice.Using(res.ModelString, port);
        }

        //the sandbox is one per process: the command line, then the home, then the project's file, and none of them turns it off
        private async Task StartSandboxAsync()
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            {
                //asked for and not there must be said, or the user trusts a wall that does not exist
                if (SandboxSource(args.Sandbox, config.Sandbox, project) is { } asked)
                    sandboxLine = TermText.Sanitize($"sandbox did not start: it works on Windows and Linux only for now, so commands run without it (asked for by {asked})");
                return;
            }
            var sandboxFolders = SandboxFoldersOverride.Value ?? SandboxFoldersDefault;
            sandbox = new Gatto.Core.Sandbox.SandboxState(cwd, home, config.SandboxGrants ?? [], sandboxFolders?.NuGet, sandboxFolders?.HttpCache, sandboxFolders?.TempParent);
            //every launch that opens a session looks for labels a killed gatto left, so nothing is built on a labelled tree whether the mode is on or not
            using var sandboxTick = args.Prompt is null ? new TickLine(Console.Out, launchTheme is not null, blankBeforeFirst: true) : null;
            var sandboxSource = SandboxSource(args.Sandbox, config.Sandbox, project);
            if (await PrepareSandboxAsync(sandbox, sandboxSource, sandboxTick, glyphs, launchTheme) is { } residue) residueLine = TermText.Sanitize(residue);
            if (sandboxSource is not null) sandboxLine = TermText.Sanitize(sandbox.Line);
        }

        private void BuildClient()
        {
            //blind only on a definite false, read live so a /model switch is seen, and a cloud endpoint answers unknown
            toolCtx = new AppToolContext(cwd, home, prompter, sessions, sandbox) { VisionBlind = () => state.ProbeServing().Vision == false };
            permissions = PermissionStore.Load(home, cwd, out var permWarning);   //a corrupt permissions file loads as no grants, so every mutating tool prompts, with a warning
            if (permWarning is not null) warn.Warn(config.Wild ? $"{permWarning}, and wild mode stays off" : permWarning);

            //one shared switch that auto-allows every permission, seeded from what the user saved for the folder, else gatto.json's wild, unless the project's file forbids it. a file that cannot be read may hold a saved off
            var wildForbiddenBy = project is { ForbidsWild: true } ? project.Shown : null;
            wildState = new WildState { On = (permissions.Wild ?? (config.Wild && permWarning is null)) && wildForbiddenBy is null, ForbiddenBy = wildForbiddenBy };

            gate = new PermissionGate(permissions, permPrompter, autoYes: args.Yes, wild: wildState, home: home, profile: state.Profile,
                skills: () => state.Skills.Skills, agentRunsUnasked: state.RunsUnasked);
            //ahead of the gate, so a write outside the role's folder is refused before anyone is asked. the role is read at each call, so a /role moves the limit
            hooks.On(HookEvent.ToolCall, payload =>
                state.Role?.WriteDir is { } dir && payload.Call is { } call && RoleWriteLimit.Refusal(cwd, [dir], call, RoleWriteLimit.OnDisk) is { } refusal
                    ? throw new InvalidOperationException(refusal)
                    : Task.CompletedTask);
            hooks.On(HookEvent.ToolCall, gate.CheckAsync);
            //the wire log is read once here from GATTO_DEBUG_WIRE and never in the request path, so off costs a null field
            var wireLog = WireLog.FromFlag(
                bare ? null : Environment.GetEnvironmentVariable("GATTO_DEBUG_WIRE"),
                WireLog.RunDirectory(home, DateTimeOffset.UtcNow, Environment.ProcessId));
            client = new OpenAiCompatClient(
                new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })   //only the connect is bounded, so a black-holed host fails fast while a long local generation runs on
                    { Timeout = System.Threading.Timeout.InfiniteTimeSpan },
                state.EndpointName, state.Endpoint, wireLog,
                //ask for progress only from a local llama-server with a known base URL
                returnProgress: state.EndpointName == "local" && state.LaunchBaseUrl is not null,
                trace: trace);
            //a role switch moves the state to another endpoint behind this address, and the client's headers, retry and login check follow it
            client.Current = () => (state.EndpointName, state.Endpoint);
            //a dropped attached image must warn the user, the sink paints a system row in the REPL and stderr for -p
            client.OnImageUnavailable = m => warn.Warn(m);
            //every request on this client feeds the footer's cost and quota, run_agent children included since they share it
            usageMeter = new UsageMeter(state.Endpoint);
            client.OnUsage = u => _ = usageMeter.Record(u);
            //the REPL fills the sink when it exists, so an answer before it was built names nothing on a screen
            client.OnServed = (requested, served) => servedSink[0]?.Invoke(requested, served);
            client.ReadsServedName = !state.ServedHere();
            //the session id the system text already names, so a bare launch, which names none, sends none
            client.CacheKey = bare ? () => null : () => sessions.Identity.IdText;
            string? vocabularyWarned = null;
            client.Specials = () =>
            {
                //only a model gatto serves has a vocabulary gatto can read
                if (!state.ServedHere() || state.Model is not { } served) return null;
                var escape = SpecialTokenEscape.ForModelFile(served.ActivePath, out var unreadable);
                if (unreadable && vocabularyWarned != served.ActivePath)
                {
                    vocabularyWarned = served.ActivePath;
                    warn.Warn($"could not read the vocabulary of {Path.GetFileName(served.ActivePath)}; text holding the model's control tokens is sent as it is");
                }
                return escape;
            };
            //a 401 the refresh could not fix runs the login rows again in the session, and -p keeps the provider's sentence
            var launchName = state.EndpointName;   //the client keeps the launch endpoint, so its lines name that one
            if (args.Prompt is null && state.Endpoint.Login is { } inPlace)
                client.LoginInPlace = async ct =>
                {
                    loginWaitSink[0]?.Invoke(true);
                    try
                    {
                        var label = await SessionLoginAsync(inPlace, launchName, ct);
                        warn.Warn($"{launchName}: logged in as {label}");
                        return true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        warn.Warn($"{launchName}: {TermText.Sanitize(ex.Message)}");
                        return false;
                    }
                    finally { loginWaitSink[0]?.Invoke(false); }
                };
            //the provider's limits are read at launch and after each turn, never per request, and a -p run has no footer to read them for
            if (args.Prompt is null && state.Endpoint.Usage is not null)
            {
                _ = usageMeter.RefreshAsync(CancellationToken.None);
                hooks.On(HookEvent.MessageEnd, ended => { _ = usageMeter.RefreshAsync(CancellationToken.None); return Task.CompletedTask; });
            }
            //the model's window on a local endpoint, the endpoint's on a cloud one, and no enforcement when neither is configured
            state.ContextBudget = state.EntryWindow(state.ModelString)
                ?? ServeCommand.ServingFor(state.ServedHere(), state.Model, state.Endpoint, state.LaunchBaseUrl).Window;
        }

        private async Task CheckWindowAsync()
        {
            //cross-check /props at every launch and let the live answer win in both directions (it does not run on the endpoint gatto serves)
            if (!state.ServedHere() && state.LaunchBaseUrl is not null && !state.Cloud)
            {
                var probeFrom = Stopwatch.GetTimestamp();
                var probedCtx = await ServeProbe.ProbeAsync(probeHttp, state.LaunchBaseUrl, CancellationToken.None, state.Endpoint.ApiKey, probeDeadline);
                probeTicks += Stopwatch.GetTimestamp() - probeFrom;
                var resolved = ConnectContext.Resolve(state.ContextBudget, probedCtx?.NCtx);
                state.ContextBudget = resolved.Budget;
                //warn with the line Resolve returned, so the budget and the message cannot disagree
                if (resolved.Line is string ctxLine) warn.Warn(ctxLine);
            }
            //interactive only, and an unconsented run stops at the caller before the fetch
            if (args.Prompt is null)
            {
                var cachedUpdate = UpdateCheck.ReadCache(home);
                if (UpdateCheck.DueForRepl(config.UpdateCheck, cachedUpdate, DateTimeOffset.Now))
                {
                    //1s to connect on the client and 3s for the whole exchange on the check's own token, so a dead host cannot stall the check
                    using var updateHttp = UpdateCheck.Client(TimeSpan.FromSeconds(1));
                    using var updateRead = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    //the line is built from the cached state, this path does not download an update
                    if (await UpdateCheck.FetchAsync(updateHttp, DateTimeOffset.Now, updateRead.Token) is { State: var fresh })
                    {
                        UpdateCheck.WriteCache(home, fresh);
                        cachedUpdate = fresh;
                    }
                }
                //the count is the session's to write, at the first line a person types
                (updateNotice, updateCounted) = UpdateCheck.LaunchNotice(home, cachedUpdate, Gatto.Core.GattoVersion.String, SelfInstall.IsInstalled(), () => DateTimeOffset.Now);
            }

            //said once at launch and after the context resolution, since before the probe a connect endpoint with no context would warn falsely
            if (ContextWarning.Compose(state.ContextBudget) is string ctxWarn)
                warn.Warn(ctxWarn);   //a null budget turns off elision and compaction, and a /model cannot reach null since a profile's context is an int
            //a model property, so a cloud endpoint with no model takes the default
            state.ReasoningHistory = state.Model?.Profile.ReasoningHistory ?? ReasoningHistory.All;
        }

        //before the client is built, since the client keeps the address it was built for and a start can move the port
        private async Task<int?> StartServerAsync()
        {
            //said before the start, so a user who left a server up knows nothing started behind their back. a line the session says is not said here too
            if (servedLine is not null && (args.Prompt is not null || !servedInSession))
                ServeNotice.SayUsing(new CliSurface(args.Prompt is null ? Console.Out : Console.Error, launchTheme, glyphs),
                    glyphs, servedLine, blank: args.Prompt is null);   //stderr under -p, where stdout is the model's text

            //non-interactive has no prompter to ask with and the table refuses on its own, so a scripted run cannot spawn a server
            var autoServe = AutoServe.Decide(
                interactive: args.Prompt is null,
                //the one rule for whether gatto serves this endpoint, a folder on another endpoint never starts a server
                gattoServesThisEndpoint: ServeCommand.ServingFor(state.ServedHere(), state.Model, state.Endpoint, state.LaunchBaseUrl).GattoServes,
                serverAnswered: serverAlreadyUp,
                consent: state.Model?.Profile.AutoServe,
                //the launch asker is pump-less, the /model add site keeps prompter where the pump is live
                canAsk: launchAsker is not null);

            //the single caller, reached on the interactive launch only, so -p can never spawn a process
            if (autoServe is AutoServeAction.Serve && state.Model is not null)   //an absent auto_serve means yes with nothing asked, and false still vetoes in the decision above
            {
                var manager = ManagerFor(home, ServeCommand.ServerBinaryFor(state.Model, config));
                //the start is watched on a live line, rich only under a theme. a plain launch gets the same rungs as committed lines, and a warning takes the line down first.
                using var startingLine = new TickLine(Console.Out, launchTheme is not null, blankBeforeFirst: true);
                //measured before the wait, so the last rung can name the size while the wait is still running
                var loadingBytes = Gatto.Core.Acquire.ModelDiscovery.SetBytesOrNull(state.Model.Profile.ActivePath);
                var end = await ServerStart.StartAndWaitAsync(
                    manager, state.Model, m => { startingLine.Finish(); warn.Warn(m); }, CancellationToken.None,
                    glyphs, LoadingLine.Over(startingLine, glyphs, launchTheme),
                    loadingBytes is { } b ? SizeWords.Gb(b, approx: true) : null,
                    moved: (model, wanted, took) => startingLine.Note(MovedRow(model, wanted, took)), attachIfLive: true);
                if (end is StartEnd.Busy) return 1;
                //a failed start leaves the session on its own address, unless another model holds it
                if (end is StartEnd.Failed && rival is not null) return 1;
                serverAlreadyUp = end is StartEnd.Started or StartEnd.AlreadyLive;
                if (serverAlreadyUp)
                {
                    servedBytes = loadingBytes;
                    //the client is built after this, at the port the record holds
                    state.Endpoint = state.Endpoint with { BaseUrl = state.LocalAddress(state.Model, state.Endpoint.BaseUrl) };
                    state.LaunchBaseUrl = state.Endpoint.BaseUrl;
                }
            }
            else if (rival is not null && state.Model is not null && ServeCommand.PortOf(state.LaunchBaseUrl) is int heldPort)
            {
                //no start can follow, and going on would answer as the model the server holds
                Console.Error.WriteLine(ServeNotice.NotServedHolds(state.Model.Id, heldPort, rival));
                return 1;
            }
            else if (autoServe is AutoServeAction.Hint && state.Model is not null)   //a declined start still says so, or the session opens on a server that never answers
                warn.Warn($"nothing is serving {state.Model.Id}. gatto serve start {state.Model.Id} when you want it.");

            //the port a swap keeps and a down model with the same profile port is armed on, set once
            if (state.ServedHere() && state.Model is not null)
                state.LaunchHomePort = ManagerFor(home, ServeCommand.ServerBinaryFor(state.Model, config)).Running(state.Model.Id) is not null
                    ? state.Model.Profile.Port : ServeCommand.PortOf(state.LaunchBaseUrl);
            return null;
        }

        //the row a start says when its profile's port is held, painted as the serve command paints it
        private string MovedRow(string model, int wanted, int took)
        {
            var text = new StringWriter();
            new ServeLines(new CliSurface(text, launchTheme, glyphs), glyphs).PortMoved(model, wanted, took);
            return text.ToString().TrimEnd('\r', '\n');
        }

        //after the client and the window, since the budget it corrects is set by the client's build
        private async Task ReadServedWindowAsync()
        {
            //read after any start so -p and an auto-served launch both see the server, and only a server holding this model speaks for its window
            if (state.ServedHere() && state.Model is not null && state.LaunchBaseUrl is not null && !state.Cloud)
            {
                var servedFrom = Stopwatch.GetTimestamp();
                var served = await ServeProbe.ProbeAsync(probeHttp, state.LaunchBaseUrl, CancellationToken.None, state.Endpoint.ApiKey, probeDeadline);
                probeTicks += Stopwatch.GetTimestamp() - servedFrom;
                if (served is not null && ModelSwitch.DescribeProbe(state.Model, served, modelsDir) is null)
                {
                    var window = ModelWindow.Resolve(state.Model.Profile.Context, served.NCtx);
                    state.ContextBudget = window.Budget;
                    if (window.Line is string windowLine) warn.Warn(windowLine);
                }
            }
        }

        private int? CommitExtensions()
        {
            commands = new Gatto.Core.Commands.CommandRegistry(state.Armed);
            //every extension that committed, in discovery order, and a tool-less one is a legal load with no tool row
            (committedExt, committedExtensions) = ExtensionHost.Commit(loadedExtensions, tools, hooks, commands, Gatto.Repl.Commands.SlashCommands.All.Select(c => c.Name).Concat(Gatto.Repl.Commands.SlashAliases.Names), extDiag, extLedger);
            //the early pass should have skipped it already, and a launch must not run on the endpoint of an extension that did not commit
            if (state.Endpoint.Owner is { } owner && !committedExtensions.Any(e => e.Name == owner))
            {
                err.WriteLine($"endpoint '{state.EndpointName}' comes from extension '{owner}', which was skipped");
                return 2;
            }
            //a read-class claim counts only from a vetted shipped extension, and an unvetted one still prompts
            ExtensionHost.GrantVettedReadClass(committedExt, ShippedExtensions.IsVetted, gate.AllowReadClass);   //keyed on the owning extension, so a colliding tool from an unvetted one gets nothing

            //recompose once here, so the first turn's prompt already has the policy block and the context blocks
            foreach (var ext in committedExtensions)
            {
                if (ext.Registrations.Policy is { } pol) policyLines.Add((ext.Name, pol));
                if (ext.Registrations.Context is { } provider) contextProviders.Add((ext.Name, provider));
            }
            if (policyLines.Count > 0 || contextProviders.Count > 0)
            {
                //the resolution and the state both hold a composition from before the extensions loaded, so both are reassigned here
                launchRes = state.ResolveRole(launchRole);
                state.Commit(launchRes.Comp, launchRes.Skills);
            }
            return null;
        }

        private void BuildLoop()
        {
            //the same ledger the fetch recorder writes, or every citation would read as never fetched. the path comes resolved as the write tools resolve it, a ~ included
            citationGate = new CitationGate(ledger, abs =>
            {
                try { return File.Exists(abs) ? File.ReadAllText(abs) : null; }
                catch (Exception) { return null; }
            }, p => Gatto.Core.Tools.ToolArgs.Resolve(cwd, p))
            { Armed = state.Comp.Gates.Contains(CitationGate.Name) };
            hooks.OnToolResult(citationGate.OnToolResultAsync);   //always registered, so a /role can still arm it

            //a one-slot holder the Repl fills once its renderer exists, and on -p it stays empty so stdout stays byte-pure
            subagentProgress = new Action<string>?[1];
            var runAgent = NewRunAgent();
            tools.Register(runAgent);   //main registry only, so a sub-agent cannot call run_agent (depth 1)

            loop = new AgentLoop(client, tools, hooks, toolCtx, state.ModelString, state.Comp.Sampling, state.Comp.ThinkingBody, state.ContextBudget,
                promptSuffix: state.Comp.ThinkingSuffix,
                reasoningHistory: state.ReasoningHistory, trace: trace) { TraceRole = state.Role.Name, OnShown = citationGate.OnShown };
            //the services the switches use, handed over once the loop exists, since the role resolves before any of them does
            state.UseServices(loop, runAgent, citationGate, probeHttp, probeDeadline, prompter, launchTheme);

            //the launch's thinking shape, which /role, /effort and the footer read and a /model derives again
            state.ReasoningMap = state.Model?.Profile.Thinking ?? state.Endpoint.Thinking;
            state.BinaryOn = Gatto.Roles.Models.Thinking.BinaryOnLevel(state.ReasoningMap);   //the map's single on-level, for a Toggle model only
            state.ThinkCap = Gatto.Roles.Models.Thinking.CapabilityOf(state.ReasoningMap, state.LaunchServing?.Capability ?? ThinkCapability.None);   //the map decides: one on-level is a Toggle, two or more are Levels, and no map falls to the template sniff
            state.ThinkOn = state.DefaultThinkOn(state.Model);

            //always applied, otherwise a binary map resolves through the role default and the footer lies about thinking on
            if (state.ThinkCap == ThinkCapability.Toggle)
                state.ApplyToggle(state.ThinkOn);
        }

        //one constructor for the session's run_agent and the prefix's, so the description a request carries is built the same way in both
        private RunAgentTool NewRunAgent() => new(   //a child's catalog is the six core built-ins, so its registry can never hold run_agent, ask_user or an extension tool
            roles: () => state.RoleFiles,
            refuseRole: state.RefuseRole,
            composeChild: state.ComposeChild,
            subagentWiring: SubagentWiring.Build(gate, cwd, diag: warn.Warn, bound: () => state.Bound, parent: hooks),   //a fresh registry per call over the shared gate, which tags each of its prompts with the role's name
            client: client,
            requestSettings: state.RequestSettings,
            parentCtx: toolCtx,
            progress: m => subagentProgress[0]?.Invoke(m),
            contextBudget: state.ContextBudget,
            reasoningHistory: state.ReasoningHistory,
            marks: CommandBanner.MarksFor(glyphs));

        private void Resume()
        {
            ResumeDecision? resumeDecision = null;
            ResumeDelta? resumeDelta = null;
            resumeLine = null;
            convo = new Conversation(state.Comp.SystemText, baseline: state.NextBaseline(state.Comp.Sources));
            convo.SetGattoRole(state.Role.Name);   //the launch role name, so messages from before a /role replay with their own tint
            resumedFrom = null;
            var resumeSpan = continuePath is null ? default : trace.Open(Gatto.Core.Trace.Resume);
            var resumeStart = Stopwatch.GetTimestamp();
            if (continuePath is { } contPath && sessions.LoadPath(contPath) is { } prior)
            {
                var loaded = Stopwatch.GetTimestamp();
                //reload the prior transcript without its stored system message, the decision below picks the one that leads
                convo.Load(prior.Where(m => m.Role != "system"));

                var priorSystem = prior.FirstOrDefault(m => m.Role == "system")?.Content;
                var stored = SessionStore.LoadBaseline(contPath);
                resumeDecision = ResumePlan.Decide(stored, convo.Baseline!, folderExists: !folderGone, effortFlagGiven: args.Effort is not null);
                if (resumeDecision.Reset is null && priorSystem is not null && stored is not null)
                {
                    //a replay sends the stored text byte for byte, its compaction block included, so the server finds the prefix it holds
                    convo.ReplaceSystem(priorSystem, stored);
                    state.BaselineSeq = stored.Seq;
                    if (args.Effort is null && stored.Thinking != LaunchState.ThinkingOf(state.Comp)) state.ResumeThinking(convo, stored.Thinking);
                    //what changed since the model last saw the sources rides the first message the user sends
                    var effective = ResumePlan.EffectiveSources(stored, prior);
                    var launchSources = state.SourcesForReplay(effective);
                    resumeDelta = ResumePlan.Delta(effective, launchSources);
                    if (ResumeUpdate.Text(resumeDelta, state.Role.Append, state.ModelAppendText()) is { } updateText)
                        convo.SetPendingUpdate(new SessionUpdate(updateText, launchSources, stored.Seq));
                }
                else
                {
                    //a reset leads with the launch's own composition and its sources, one sequence above the stored one
                    state.BaselineSeq = (stored?.Seq ?? 0) + 1;
                    var fresh = convo.Baseline! with { Seq = state.BaselineSeq };
                    convo.ReplaceSystem(Compactor.KeepSummary(state.Comp.SystemText, priorSystem), fresh);
                }

                var decided = Stopwatch.GetTimestamp();
                //restore from the sidecar beside the resumed file, they stay in memory and a new save writes its own
                ledger.RestoreFrom(SessionFiles.Sidecar(contPath, SessionFiles.Ledger));
                var restored = Stopwatch.GetTimestamp();
                //what the session was shown, from every file of its chain, so a reply after the resume is read as one before it
                var chain = SessionStore.IdentityOf(contPath) is { } chainOf ? sessions.ChainOf(chainOf.Id) : [];
                citationGate.Reset();
                citationGate.Rebuild((chain.Count > 0 ? chain : [contPath]).Select(f =>
                {
                    var folder = SessionStore.CwdOf(f) ?? cwd;
                    return ((IReadOnlyList<ChatMessage>)sessions.LoadPath(f), (Func<string, string>)(p => Gatto.Core.Tools.ToolArgs.Resolve(folder, p)));
                }));
                var chained = Stopwatch.GetTimestamp();
                resumedFrom = sessions.Identity.Name is { } resumedName ? $"{resumedName} ({SessionStamp(contPath)})" : SessionStamp(contPath);   //a named session is resumed by its name
                //each step's share, so a slow resume names the step that took the time
                resumeSpan.Set("load_us", (loaded - resumeStart) * 1_000_000 / Stopwatch.Frequency);
                resumeSpan.Set("decide_us", (decided - loaded) * 1_000_000 / Stopwatch.Frequency);
                resumeSpan.Set("ledger_us", (restored - decided) * 1_000_000 / Stopwatch.Frequency);
                resumeSpan.Set("chain_us", (chained - restored) * 1_000_000 / Stopwatch.Frequency);
                //the count is gatto's estimate, the server's own arrives on the first request after this mark
                resumeSpan.Set("records", prior.Count);
                if (trace.Enabled) resumeSpan.Set("est_tokens", ContextBudget.Estimate(convo.Messages));
                resumeSpan.Dispose();
                trace.MarkResume();

                //printed on stdout, or on stderr under -p where stdout is model text by contract
                (args.Prompt is null ? Console.Out : Console.Error)
                    .WriteLine($"gatto: session {Path.GetFullPath(contPath)}");

                //computed once from the decision and the update that was set, never from a second comparison
                resumeLine = ResumeUpdate.Line(resumeDecision!, convo.PendingUpdate is null ? null : resumeDelta, goneFolder, cwd);
                if (args.Prompt is not null && resumeLine is not null) Console.Error.WriteLine(resumeLine);
            }
        }

        //the launch span closes where the user can first act, before the -p turn or when the session first waits for input
        private void CloseLaunch()
        {
            static long Us(long ticks) => ticks * 1_000_000 / Stopwatch.Frequency;
            launchSpan.Set("home_us", Us(homeTicks));
            launchSpan.Set("shipped_us", Us(shippedTicks));
            launchSpan.Set("context_files_us", Us(state.ContextFilesTicks));
            launchSpan.Set("memory_us", Us(state.MemoryTicks));
            launchSpan.Set("probe_us", Us(probeTicks));
            launchSpan.Dispose();
        }

        private async Task<int> RunOneShotAsync(string prompt)
        {
            //stderr only, the -p contract keeps stdout for model text
            if (WildNotice(permissions, wildState, config.Wild) is { } wildLine) Console.Error.WriteLine(wildLine);
            if (residueLine is not null) Console.Error.WriteLine(residueLine);
            if (sandboxLine is not null) Console.Error.WriteLine(sandboxLine);
            using var oneShotCts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;   //the first Ctrl+C cancels the turn instead of killing the process
                try { oneShotCts.Cancel(); } catch (ObjectDisposedException) { }
            };
            Console.CancelKeyPress += cancelHandler;
            //set for the whole -p run, so a kill mid-run still saves what was written
            loop.OnRoundPersisted = sessions.Save;
            //a headless run compacts on the same threshold as a session, so a long task outlives the window instead of ending on a 400
            var oneShotArmedAt = config.AutoCompact;
            var oneShotUsage = new ContextUsageState();
            oneShotUsage.SeedFrom(convo.Messages);   //a --continue keeps the last reply's cut, a fresh conversation has no reply and seeds nothing
            loop.EnableAutoCompact(
                oneShotArmedAt is null ? null
                    : new OneShotCompaction(client, state.ModelString, loop, convo, state.ContextBudget, oneShotUsage, sessions, state.RecomposeSystem, glyphs.Dot),
                oneShotUsage, oneShotArmedAt);
            if (resumedFrom is null) Gatto.Repl.Repl.SeedFirstMessage(convo, state.Role.FirstMessage);   //a resumed transcript already opened with it
            CloseLaunch();
            try
            {
                //the one command -p reads is a held skill typed by its name, by the rule the REPL applies, and any other prompt goes as typed
                var invoked = Gatto.Repl.Repl.MatchSkill(prompt.Trim(), Gatto.Repl.Repl.Invocable(state.Skills.Skills, commands.Rows.Select(row => row.Name)));
                var r = invoked is { } skill
                    ? await loop.RunTurnAsync(convo, convo.UserRecord(Gatto.Core.Skills.SkillInvocation.Message(skill.Skill, skill.Arg),
                        skill: Gatto.Core.Skills.SkillInvocation.Mark(skill.Skill, skill.Arg)), new OneShotObserver(), oneShotCts.Token)
                    : await loop.RunTurnAsync(convo, prompt, new OneShotObserver(), oneShotCts.Token);
                sessions.Save(convo);   //this sets CurrentPath, so the stop-reason line must come after it
                Console.WriteLine();
                WriteStopReasonJson(r, sessions.CurrentPath);
                return r.Outcome == TurnOutcome.Completed ? 0 : 1;
            }
            catch (GattoConnectionException ex)
            {
                //no JSON line here, a headless caller reads that absence as gatto itself failing
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;   //a static event, so detach it and the handler cannot outlive this run
                trace.Flush();
            }
        }

        private async Task<int> RunReplAsync()
        {
            if (residueLine is not null) launchWarnings.Add(residueLine);
            //said after the banner with the launch warnings, a line written before it is under the alt screen. its own row, since it is this launch's state and never saved
            string? wildLaunchNotice = WildNotice(permissions, wildState, config.Wild) is { } wildNotice
                ? (wildState.On ? $"{wildNotice} {glyphs.Dot} /safe to turn off" : wildNotice)
                : null;

            //the one helper /role and /model also read, so a rebuild matches the launch footer
            string? initialThinkingName = state.ThinkingFooterName();

            //the same registry the loop advertises from, so /tools describes this session, and committedExt adds which script owns each tool
            var toolOrigins = committedExt.ToDictionary(c => c.Name, c => c.Extension.Name, StringComparer.Ordinal);
            Func<IReadOnlyList<Gatto.Repl.Prompts.ToolInfo>> listTools = () => tools.Specs()
                .Select(s => new Gatto.Repl.Prompts.ToolInfo(s.Name, s.Description, toolOrigins.GetValueOrDefault(s.Name)))
                .ToList();
            //the running seat's lines by the filter the prompt was composed with, read at each view so a /role moves them too
            Func<IReadOnlyList<(string Extension, string Line)>> listPolicy = () => state.PolicyFor(state.Role);
            //the folder at each view joined with the launch's ledger, so a toggle and a file that came or went show at once
            var servingSource = state.Endpoint.Owner;
            var extensionsFolder = Path.Combine(home, "extensions");
            Func<IReadOnlyList<Gatto.Repl.Prompts.ExtensionView>> listExtensions = () => ExtensionRows.Build(
                extensionsFolder, extLedger, state.Armed, committedExtensions,
                name => [.. committedExt.Where(c => c.Extension.Name == name).Select(c => c.Name)],
                name => [.. commands.RowsAll.Where(r => r.Origin == name).Select(r => r.Name)],
                servingSource, OriginFacts.At(home, ShippedExtensions.VettedContentHashes), ExtensionRows.OffOnDisk(home));
            //the flag moves first, so the session follows the key whatever the file does, and a failed write comes back as its line
            Func<string, bool, string?> setExtension = (name, on) => ExtensionToggle.Set(state.Armed, home, name, on, _terminal);
            //what a remove asks of this session: the tools it advertises now, so a tool a role left out costs no re-read
            Func<bool, Gatto.Core.Repos.RemoveSession> removeSession = talked => new(servingSource, state.EndpointsOf,
                source => tools.Specs().Any(t => string.Equals(toolOrigins.GetValueOrDefault(t.Name), source, StringComparison.OrdinalIgnoreCase)), talked,
                endpoint => ExtensionsCommand.RolesNaming(Path.Combine(home, "roles"), endpoint));

            //said the first time this home runs an interactive session on a cloud endpoint, and the marker file is what makes it once
            string? cloudNotice = null;
            var cloudMarker = Path.Combine(home, "cloud-notice-shown");
            if (state.Cloud && args.Prompt is null && !File.Exists(cloudMarker))
            {
                cloudNotice = CloudEndpoint.Notice(glyphs.Cloud, state.ModelString);
                try { File.WriteAllText(cloudMarker, ""); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   //a home that cannot take the marker says the notice again next launch
            }

            var slotsHttp = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2) })   //untimed, since a timed client aborts each poll and the ticker's own ceiling is the deadline, and ConnectTimeout still fails fast
                { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            Gatto.Core.Client.ISlotsReader? slotsReader = state.EndpointName == "local" && state.LaunchBaseUrl is not null   //a local llama-server only, the fallback for a server that streams no progress
                //the key the server was started with, without it a keyed server stops the prefill indicator
                ? new Gatto.Core.Client.HttpSlotsReader(slotsHttp, state.LaunchBaseUrl, state.Endpoint.ApiKey)
                : null;

            //the seams below are the launch endpoint's, so their lines name it even after a /role moves to another at the same address
            var sessionEndpoint = state.EndpointName;

            //a non-local endpoint that names no models has no rows to offer, the local shelf is not its to switch to
            var unlistedRemote = !state.ServedHere() && state.Listed is not { Count: > 0 };

            //the reply check reads an interactive turn alone, so -p draws no row and its stdout stays the model's text
            var citedSink = new Action<IReadOnlyList<string>>?[1];
            citationGate.Cited = links => citedSink[0]?.Invoke(links);
            hooks.On(HookEvent.MessageEnd, citationGate.OnMessageEndAsync);

            //the hint reads the same two locals as the reuse line, so the two sentences cannot disagree about what is loaded
            var repl = new Gatto.Repl.Repl(loop, convo, state.Role.Name, state.ModelString, sessions, client, state.Endpoint.Context, state.ContextBudget, cwd, state.RecomposeSystem, state.SwitchRole, wildState, on => permissions.SetWild(on, persist: true), hooks, themeMode, subagentProgress, resumedFrom: resumedFrom, reasoning: config.ReasoningMode, thinkingName: initialThinkingName, setEffort: state.SetEffort, listEfforts: state.ListEfforts, glyphs: glyphs, purrSet: Gatto.Repl.Render.Chrome.PurrFrames.RandomFromPool, versionLine: CommandBanner.DottedVersion(Gatto.Core.GattoVersion.String, Gatto.Core.GattoVersion.Build ?? "", CommandBanner.IsDevBuild(), glyphs), pump: pump, chrome: chrome, switchModel: state.SwitchModel, setDefault: id => ModelSwitch.Persist(home, state.EndpointName, state.OwnerOf(state.EndpointName), id),   //the role name as ResolveRole cased it from disk, which the banner and the status line key on
                        launchServing: state.LaunchServing, probeServing: state.ProbeServing, listModels: unlistedRemote ? null : state.ListModels, picker: replPicker, slotsReader: slotsReader, warn: warn, altScreen: config.AltScreen, dumpOnExit: config.DumpOnExit, thinkingIsToggle: state.ThinkCap == ThinkCapability.Toggle, thinkingIsUnavailable: state.ThinkingUnavailable(), mouseEnabled: config.Mouse && config.AltScreen && pump is not null, wheelLines: config.WheelLines, copyOnSelect: config.CopyOnSelect, resumedPath: continuePath, resumeLine: resumeLine,
                modelMarkLegend: !state.ServedHere() ? "current" : "loaded",
                setDefaultEffort: state.SetModelDefaultEffort,
                //read at the moment a connection is lost, through the current model, so a /model switch is followed
                serverGone: () => state.Model is { } served
                    ? ServeLines.GoneLine(ServeCommand.SessionDead(ManagerFor(home, ServeCommand.ServerBinaryFor(served, config)), state.LaunchBaseUrl, served.Id), glyphs)
                    : null,
                        autoCompact: config.AutoCompact, permissions: permissions, listTools: listTools, listPolicy: listPolicy, listSkills: () => state.Skills, listedSkills: () => state.LastListedSkills, skillsList: config.SkillsList, commands: commands, memoryAside: MemoryIndex.Aside(launchRes.MemoryShownLines, launchRes.MemoryTruncatedLines), openLink: OperatingSystem.IsLinux() ? BrowserOpen.Open : null, cloudNotice: cloudNotice, sandboxNotice: sandboxLine, updateNotice: updateNotice, updateCounted: updateCounted, wildNotice: wildLaunchNotice, inbox: config.Inbox, inboxPause: config.InboxPause, servedNotice: servedInSession && servedLine is not null ? TermText.Sanitize(ServeNotice.Text(servedLine)) : null, launchWarnings: launchWarnings, cloud: state.Cloud, readUsage: usageMeter.Read, onUsageChanged: repaint => usageMeter.Changed = repaint,piggyback: piggyback, turnAbort: turnAbort,
                //a session with no model talks to a server gatto does not manage, so the notice says that instead of offering a model fix
                unmanagedNotice: !state.ServedHere() && state.Listed is not { Count: > 0 } && !state.Cloud ? UnmanagedSession.ModelUnavailable(state.LaunchBaseUrl) : null,
                cloudSwitchHint: unlistedRemote && state.Cloud ? CloudSwitchHint(state.EndpointName) : null,
                unmanagedVisionNotice: !state.ServedHere() ? UnmanagedSession.VisionUnavailable(state.LaunchBaseUrl) : null,
                deafWatch: deafWatch,
                wildFromHome: config.Wild, sandbox: sandbox,
                defaultRole: config.DefaultRole ?? RoleFile.DefaultName,
                roleTint: state.Role.ParsedTint(), roleAvatar: state.Role.Avatar, firstMessage: state.Role.FirstMessage,
                armTasks: tasks => ((AppToolContext)toolCtx).Tasks = tasks,
                listExtensions: listExtensions, setExtension: setExtension, extensionCommands: ExtensionsCommand.Bind(home, _terminal, session: removeSession, armed: state.Armed), recomposeFor: state.RecomposeSystem,
                readAllowance: (fresh, ct) => fresh ? usageMeter.RefreshAsync(ct).ContinueWith(_ => usageMeter.Read(), TaskScheduler.Default) : Task.FromResult(usageMeter.Read()),
                allowanceEndpoint: state.EndpointName,
                loginNow: state.Endpoint.Login is { } sessionLogin ? ct => SessionLoginAsync(sessionLogin, sessionEndpoint, ct) : null,
                logoutNow: state.Endpoint.Logout is { } logout ? () => { logout(); return $"logged out of {sessionEndpoint}"; } : null,
                noLoginLine: $"endpoint {state.EndpointName} has no login",
                newSession: citationGate.Reset, citedSink: citedSink,
                noAllowanceLine: state.ServedHere() ? Gatto.Repl.Repl.LocalAllowance
                    : usageMeter.Read().HasReader ? null : $"endpoint {state.EndpointName} reports no allowance",
                //read when /context asks, so a /role, /model, /new or compaction since is followed. the shape is the loop's last request, its tools split by origin
                contextInputs: usage =>
                {
                    var shape = loop.RequestShape;
                    return new ContextInputs(state.ModelString, state.LastComposedSystem, state.LastSystemParts ?? [],
                        [.. shape.Tools.Where(t => !tools.IsExtension(t.Name))], [.. shape.Tools.Where(t => tools.IsExtension(t.Name)).Select(t => (tools.OriginOf(t.Name) ?? t.Name, t))],
                        shape, state.ContextBudget, loop.ArmedAutoCompactAt, usage.Ratio, usage.LastPromptTokens, loop.LastTimings, loop.LastUsage,
                        state.EntryOf(state.ModelString)?.Windows);
                },
                //a cloud endpoint has no llama-server routes, any other may and falls back to the estimate when it does not
                tokenCounter: state.Cloud ? null : client,
                //a connect session has no profile.json to point at, so the hint is null there
                visionFixHint: state.ServedHere() && state.Model is not null
                    ? UnmanagedSession.VisionFixBesideTheModel(state.Model.Profile.ActivePath)
                    : null,
                //re-read on every call, a launch snapshot would keep showing the file the session started on
                modelFiles: !state.ServedHere() || state.Model is null ? null : () =>
                {
                    try
                    {
                        return [.. Gatto.Roles.Models.Model.Load(modelsDir, state.Model.Id).Profile.Files
                            .Select(f => (f.Quant ?? Path.GetFileNameWithoutExtension(f.Path), f.Active))];
                    }
                    //a profile that went unloadable mid-session returns an empty list, this must not take the REPL down
                    catch (GattoConfigException) { return []; }
                },
                //the bodies live in QuantEdit, which refuses before it asks (the confirm needs the wizard prompter and the serving state here)
                switchQuant: !state.ServedHere() || state.Model is null ? null : (Func<string, string>)(name =>
                    QuantEdit.Switch(modelsDir, state.Model, name,
                        () => ServeCommand.SessionServer(ManagerFor(home, ServeCommand.ServerBinaryFor(state.Model, config)), state.LaunchBaseUrl, state.Model.Id) is not null,
                        Confirming(prompter),
                        //the same stop, start and restore the model switch uses, so there is one copy of the hardest half
                        restart: (previous, reloaded) => ServeCommand.SwapServerAsync(
                            ManagerFor(home, ServeCommand.ServerBinaryFor(reloaded, config)),
                            previous.Id, ServeCommand.PortOf(state.LaunchBaseUrl), previous, reloaded, warn.Warn,
                            glyphs).GetAwaiter().GetResult())),
                //forgetting a file is its own command, the switch only changes which one is active
                removeQuant: !state.ServedHere() || state.Model is null ? null : (Func<string, string>)(name =>
                    QuantEdit.Remove(modelsDir, state.Model, name,
                        () => ServeCommand.SessionServer(ManagerFor(home, ServeCommand.ServerBinaryFor(state.Model, config)), state.LaunchBaseUrl, state.Model.Id) is not null,
                        Confirming(prompter))),
                noTerminal: _terminal.Refuses)
    ;
            repl.OnReady = CloseLaunch;
            servedSink[0] = repl.SetServedName;
            loginWaitSink[0] = repl.LoginWait;
            sessionOpened = true;
            var replExit = await repl.RunAsync(CancellationToken.None);
            trace.Flush();

            //the key stops only the server of a session on the local endpoint. a connect session never used the server this home records.
            InkedLine? serverLine = null;
            if (config.StopServerOnExit && state.ServedHere() && state.Model is not null && state.LaunchBaseUrl is not null)
            {
                var stopped = ServeLines.AtExit.AfterStop(
                    ServeCommand.StopSessionServer(ManagerFor(home, config.LlamaServer ?? ""), state.LaunchBaseUrl, state.Model.Id),
                    serverAlreadyUp, glyphs);
                //a failed stop is a real failure, so it goes to the warning sink and no server line is shown
                if (stopped is { WentWrong: true }) warn.Warn(stopped.Text);
                else serverLine = stopped?.Words;
            }
            else serverLine = ServeNotice.ExitHint(serverAlreadyUp, servedBytes, glyphs);

            //one writer and one order for everything read at the end, so a pipe cannot get the lines out of order
            ExitBlock.Write(new CliSurface(Console.Out, launchTheme, glyphs), glyphs,
                farewell: repl.Ended?.Farewell ?? false, resume: repl.Ended?.Resume ?? false, serverLine, endedTasks: repl.Ended?.EndedTasks ?? 0);
            return replExit;
        }
    }

    internal const int MemoryBudgetFloor = 1700, MemoryBudgetCeiling = 4000;

    //a slice of the model's context clamped to a floor that carries the facts that change a first move and a ceiling that keeps the block glanceable in every prefix
    internal static int DerivedMemoryBudget(int? modelContext)
    {
        if (modelContext is not int ctx || ctx <= 0) return MemoryBudgetFloor;   //an unknown context takes the floor rather than a guess
        return Math.Clamp(ctx * 2 / 100, MemoryBudgetFloor, MemoryBudgetCeiling);
    }

    //the stop reason a headless caller reads off the -p JSON, and a length cut is a finish reason of length on a completed turn
    internal static string OutcomeString(TurnResult r) => r.Outcome switch   //a length cut stays completed with exit 0, and only this string tells it from a clean stop
    {
        TurnOutcome.Cancelled => "cancelled",
        TurnOutcome.Truncated => r.Truncation == TruncationKind.Stream ? "truncated_stream" : "truncated_length",
        _ => r.FinishReason == "length" ? "truncated_length" : "completed",
    };

    //the launch sink: the carried list alone when the face says the line after the banner, so the main screen keeps no copy under the alt screen, else stderr
    internal static Action<string> LaunchSink(List<string> carried, bool carry) => m =>
    {
        if (carry) carried.Add(m);
        else Console.Error.WriteLine($"! {m}");
    };

    //the residue sweep and the plant each walk a packages folder's every entry, so an interactive launch draws them on the serve start's live line, one line for both. -p passes no line
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static async Task<string?> PrepareSandboxAsync(Gatto.Core.Sandbox.SandboxState sandbox, string? source, TickLine? line, GlyphSet glyphs, Theme? theme)
    {
        var residue = sandbox.HasResidue();
        if (!residue && source is null) return null;
        string? Work()
        {
            var said = residue ? sandbox.RemoveResidue() : null;
            if (source is not null) sandbox.TurnOn(source);
            return said;
        }
        if (line is null) return Work();
        var words = residue ? $"removing labels left by an earlier session{glyphs.Ellipsis}" : $"preparing the sandbox{glyphs.Ellipsis}";
        var work = Task.Run(Work);
        var from = Stopwatch.GetTimestamp();
        var frame = 0;
        do
        {
            line.LivePainted(LoadingRow.Render(words, Stopwatch.GetElapsedTime(from), glyphs, theme, frame++), glyphs);
            await Task.WhenAny(work, Task.Delay(ResidueFrame)).ConfigureAwait(false);
        } while (!work.IsCompleted);
        line.Finish();
        return await work.ConfigureAwait(false);
    }

    private static readonly TimeSpan ResidueFrame = TimeSpan.FromMilliseconds(Setup.AuditionTicker.FrameMs);   //the pulse's step, one home for it

    //what turns the sandbox on, the command line first, then the home, then the project's file. null leaves it off
    internal static string? SandboxSource(bool flag, bool fromHome, ProjectSettings? project) =>
        flag ? "--sandbox"
        : fromHome ? "gatto.json"
        : project is { TurnsSandboxOn: true } ? project.Shown
        : null;

    //the launch line about wild mode: on from a project grant, or off against what gatto.json or the grant says. null when wild is plainly off, and when gatto.json turned it on, since the user chose it for every launch
    internal static string? WildNotice(PermissionStore permissions, WildState wild, bool wildFromHome) =>
        wild.On && wildFromHome ? null
        : wild.On ? "wild mode: ON for this project, stored in your gatto home"
        : (permissions.Wild == true || wildFromHome) && wild.ForbiddenBy is { } by ? $"wild mode: off, {TermText.Sanitize(by)} sets \"wild\": false for this project"
        : wildFromHome && permissions.Wild == false ? "wild mode: off for this project"
        : null;

    //call it after sessions.Save, since CurrentPath is null before the first save, and a connection failure exits 1 with no line at all
    private static void WriteStopReasonJson(TurnResult r, string? sessionPath)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))   //a JSON writer, so last_error is escaped
        {
            w.WriteStartObject();
            w.WriteString("outcome", OutcomeString(r));
            w.WriteNumber("rounds", r.Rounds);
            if (sessionPath is not null) w.WriteString("session_path", sessionPath); else w.WriteNull("session_path");
            if (r.LastError is not null) w.WriteString("last_error", r.LastError); else w.WriteNull("last_error");
            w.WriteNumber("schema_version", SessionStore.SchemaVersion);
            w.WriteEndObject();
        }
        Console.Error.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    //the human stamp for a session file, read from the ticks in its name, neutral when they will not parse
    private static string SessionStamp(string sessionPath)
    {
        var stem = Path.GetFileNameWithoutExtension(sessionPath);
        var dash = stem.LastIndexOf('-');
        //a 19-digit stem can parse as a long yet overflow DateTime, so the neutral label must hold there too
        if (dash >= 0 && long.TryParse(stem[(dash + 1)..], out var ticks) && ticks <= DateTime.MaxValue.Ticks)
            return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return "previous session";
    }

    //the size words for a model id alone, null when this home cannot load the id
    private static string? SizeWordsOnDiskOrNull(string home, string modelId)
    {
        try
        {
            var model = Gatto.Roles.Models.Model.Load(Path.Combine(home, "models"), modelId);
            return Gatto.Core.Acquire.ModelDiscovery.SetBytesOrNull(model.Profile.ActivePath) is { } bytes
                ? SizeWords.Gb(bytes, approx: true)
                : null;
        }
        catch (Exception) { return null; }
    }

    //the audition knows its model by id only, so it reads the size the same way every other site does
    internal static string? AuditionSize(string home, string modelId) => SizeWordsOnDiskOrNull(home, modelId);

}
