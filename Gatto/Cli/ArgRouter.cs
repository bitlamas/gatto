namespace Gatto.Cli;

public sealed record ParsedArgs(
    string Command, string? Role, string? Model, string? Prompt, bool Continue, bool Yes,
    string? Subcommand = null, string? Target = null, bool Detach = false,
    //the id resumes that one session, null just resumes the latest for the folder (trailing so existing ParsedArgs calls still compile)
    string? ContinueId = null,
    //serve status and a detached serve start read this, every other command leaves it false
    bool Json = false,
    string? Endpoint = null,
    Gatto.Roles.Models.ThinkingLevel? Effort = null,
    bool Sandbox = false,
    //every word after the command, for a command that checks its own words and their count, null for every other command
    IReadOnlyList<string>? Rest = null,
    //only serve stop reads this, the stop of every server
    bool All = false,
    //only audition reads this, the five-task check in place of the work audition
    bool Lite = false);

public static class ArgRouter
{
    //a word gatto acts on must never read as a role name, and the child word comes from HardwareProbe.ChildWord so it has one home
    private static readonly string[] Reserved =
        { "serve", "doctor", "status", "audition", "model", "setup", "uninstall", "update", "sessions", "inbox", "extensions",
          Gatto.Core.Hardware.HardwareProbe.ChildWord };
    private static readonly string[] ServeSubcommands = { "start", "stop", "status" };
    private static readonly string[] InboxSubcommands = { "hook", "open", "off" };

    public static ParsedArgs Parse(string[] argv)
    {
        var command = "launch";
        //null when no bare word was typed, the launch resolves it against gatto.json
        string? role = null;
        string? model = null, prompt = null, continueId = null, endpoint = null;
        Gatto.Roles.Models.ThinkingLevel? effort = null;
        var cont = false;
        var yes = false;
        var sandbox = false;

        var i = 0;
        if (argv.Length > 0 && !argv[0].StartsWith('-'))
        {
            //a non-reserved bare token is a role name. roles are user files, so the router stays a pure parser and GattoApp exits 2 with the list when the name is unknown
            if (Reserved.Contains(argv[0])) return ParseReserved(argv, role);
            role = argv[0];
            i = 1;
        }

        for (; i < argv.Length; i++)
        {
            //the joined form carries any prompt, one that starts with two dashes included
            if (JoinedPrompt(argv[i]) is { } joined)
            {
                prompt = joined;
                continue;
            }
            switch (argv[i])
            {
                case "-m" or "--model":
                    model = i + 1 < argv.Length ? argv[++i] : throw new ArgumentException($"missing value for {argv[i]}");
                    break;
                case "-p" or "--prompt":
                    if (i + 1 >= argv.Length) throw new ArgumentException($"missing value for {argv[i]}");
                    //an option in the prompt's place would be sent as the prompt and the real prompt refused as an option
                    if (argv[i + 1].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException(
                            $"{argv[i]} needs the prompt right after it, and {argv[i + 1]} is an option. "
                            + $"to send a prompt that starts with --, write {argv[i]}=\"...\"");
                    prompt = argv[++i];
                    break;
                case "--continue":
                    cont = true;
                    //the id takes the next token only when it doesn't start with a dash, a flag after --continue leaves the id empty
                    if (i + 1 < argv.Length && !argv[i + 1].StartsWith('-'))
                        continueId = argv[++i];
                    break;
                case "-e" or "--endpoint":
                    endpoint = i + 1 < argv.Length ? argv[++i] : throw new ArgumentException($"missing value for {argv[i]}");
                    break;
                case "--effort":
                    effort = i + 1 < argv.Length ? Level(argv[++i]) : throw new ArgumentException($"missing value for {argv[i]}");
                    break;
                case "--yes":
                    yes = true;
                    break;
                case "--sandbox":
                    sandbox = true;
                    break;
                case "-h" or "--help":
                    return new ParsedArgs("help", role, null, null, false, false);
                case "--version":
                    return new ParsedArgs("version", role, null, null, false, false);
                default:
                    throw new ArgumentException($"unknown option: {argv[i]}");
            }
        }
        if (effort is not null && prompt is null)
            throw new ArgumentException("--effort works with -p and with gatto audition. in the REPL, /effort sets the level");
        return new ParsedArgs(command, role, model, prompt, cont, yes, ContinueId: continueId, Endpoint: endpoint, Effort: effort, Sandbox: sandbox);
    }

    //a bad level is a usage error here, before a config load or a launch can give it a second message
    private static Gatto.Roles.Models.ThinkingLevel Level(string typed)
    {
        try { return Gatto.Roles.Models.Thinking.Parse(typed); }
        catch (Gatto.Core.GattoConfigException ex) { throw new ArgumentException(ex.Message); }
    }

    //the prompt of -p=... or --prompt=..., null for any other argument
    private static string? JoinedPrompt(string arg) =>
        arg.StartsWith("-p=", StringComparison.Ordinal) ? arg[3..]
        : arg.StartsWith("--prompt=", StringComparison.Ordinal) ? arg[9..]
        : null;

    //a reserved command takes a bare subcommand and one bare target. serve and inbox check their subcommand, and a bare gatto serve means status where a bare gatto inbox is a usage error
    private static ParsedArgs ParseReserved(string[] argv, string? role)
    {
        //asking for help must never run the command, a dropped flag once started a full audition
        if (argv.Any(a => a is "-h" or "--help")) return new ParsedArgs("help", role, null, null, false, false);

        if (argv[0] == "audition") return ParseAudition(argv, role);

        var command = argv[0];
        //extensions reads its words by position, a dash word and a count past three included, so nothing is dropped before it checks them
        if (command == "extensions") return new ParsedArgs(command, role, null, null, false, false, Rest: argv[1..]);
        string? sub = argv.Length > 1 && !argv[1].StartsWith('-') ? argv[1] : null;
        string? target = argv.Length > 2 && !argv[2].StartsWith('-') ? argv[2] : null;

        //the --detach flag runs serve start in the background (spawn, poll to ready, return) while the default streams the log and blocks until Ctrl+C
        var detach = argv.Any(a => a is "--detach" or "-d");

        //the --json flag belongs to serve status and a detached serve start, scanned as a bare flag so status works with or without the subcommand typed
        var json = argv.Any(a => a is "--json" or "-j");

        var all = false;
        if (command == "serve")
        {
            sub ??= "status";
            if (!ServeSubcommands.Contains(sub))
                throw new ArgumentException(
                    $"unknown serve subcommand '{sub}'. Valid: {string.Join(", ", ServeSubcommands)}");
            all = ServeWords(argv, sub);
        }

        string? model = null;
        //a bare gatto inbox runs nothing, the hook is what the other harness calls and open and off are what the skill runs
        if (command == "inbox")
        {
            if (sub is null) throw new ArgumentException("gatto inbox needs a subcommand. Valid: hook, open, off");
            if (!InboxSubcommands.Contains(sub))
                throw new ArgumentException($"unknown inbox subcommand '{sub}'. Valid: hook, open, off");
            //the skill tells open the model id from the seat's own prompt
            if (Array.IndexOf(argv, "--model") is var at and >= 0)
                model = at + 1 < argv.Length ? argv[at + 1] : throw new ArgumentException("missing value for --model");
        }

        //only the sessions sweep takes --yes here, since setup falls through to a launch that reads it as tool approval
        var yes = command == "sessions" && argv.Any(a => a == "--yes");

        //model takes new as its one subcommand, and RunModelAsync refuses a target or any other subcommand
        return new ParsedArgs(command, role, model, null, false, yes, sub, target, Detach: detach, Json: json, All: all);
    }

    //one model and two flags, on either side of it. a run takes minutes, so a word it doesn't know is refused before one starts
    private static ParsedArgs ParseAudition(string[] argv, string? role)
    {
        string? target = null;
        Gatto.Roles.Models.ThinkingLevel? effort = null;
        var lite = false;
        for (var i = 1; i < argv.Length; i++)
        {
            if (argv[i] == "--lite") lite = true;
            else if (argv[i] == "--effort") effort = i + 1 < argv.Length ? Level(argv[++i]) : throw new ArgumentException($"missing value for {argv[i]}");
            else if (argv[i].StartsWith('-')) throw new ArgumentException($"unknown audition flag '{argv[i]}'. Valid: --lite, --effort <level>");
            else target = target is null ? argv[i] : throw new ArgumentException($"gatto audition takes one model, and '{argv[i]}' is a second.");
        }
        if (lite && effort is not null) throw new ArgumentException("--lite runs the check at the model's own level, so it takes no --effort.");
        return new ParsedArgs("audition", role, null, null, false, false, Target: target, Effort: effort, Lite: lite);
    }

    private static readonly string[] ServeFlags = { "--detach", "-d", "--json", "-j", "--all" };

    //every word after the verb is read, so a stop never acts on more than was typed. true when --all was asked of a stop that names no model
    private static bool ServeWords(string[] argv, string sub)
    {
        var words = argv.Skip(argv.Length > 1 && !argv[1].StartsWith('-') ? 2 : 1).ToList();
        if (words.FirstOrDefault(w => w.StartsWith('-') && !ServeFlags.Contains(w)) is { } flag)
            throw new ArgumentException($"unknown serve flag '{flag}'. Valid: {string.Join(", ", ServeFlags)}");
        var named = words.Where(w => !w.StartsWith('-')).ToList();
        if (named.Count > 1)
            throw new ArgumentException($"gatto serve {sub} takes one model, and '{named[1]}' is a second.");
        var all = words.Contains("--all");
        if (all && (sub != "stop" || named.Count > 0))
            throw new ArgumentException("--all goes with gatto serve stop, and takes no model.");
        //a foreground start writes the engine's log to the console, so no object could stand alone on stdout
        if (sub == "start" && words.Any(w => w is "--json" or "-j") && !words.Any(w => w is "--detach" or "-d"))
            throw new ArgumentException("--json on gatto serve start goes with --detach.");
        return all;
    }
}
