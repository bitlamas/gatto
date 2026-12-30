using Gatto.Cli.Launch;
using Gatto.Core;
using Gatto.Core.Client;
using Gatto.Core.Home;
using Gatto.Roles.Models;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Cli;

//gatto serve, and the start, stop and swap of a server that the launch and a model switch share
internal static class ServeCommand
{
    //routes start|stop|status to ServeManager, where start without a target falls back to gatto.json's default model. a config error exits 2, anything else 1
    internal static async Task<int> RunServeAsync(ParsedArgs args, CommandContext? context = null)
    {
        var ctx = context ?? CommandContext.Production();
        //a start asked for json writes its object on every exit, a config that will not load included, so it branches before the load
        if (args.Subcommand == "start" && args.Json) return await StartJsonAsync(args, ctx);
        var home = ctx.Home;
        GattoHome.EnsureInitialized(home);

        GattoConfig config;
        try { config = GattoConfig.Load(home); }
        catch (GattoConfigException ex) { Console.Error.WriteLine(ex.Message); return 2; }

        var manager = GattoApp.ManagerFor(home, config.LlamaServer ?? "");

        //serve status --json stays bare as a json start does, a parser reads it and a cat above the object breaks it
        var framed = !(args.Subcommand == "status" && args.Json);
        //the frame opens here and closes in the finally, and the glyph set is passed so a plain console does not draw tofu
        var glyphs = CommandBanner.GlyphsFor(home);
        if (framed)
            CommandBanner.WriteHeader(ctx.Out, ctx.Theme,   //the header names the command only, the manager prints the model in the body
                "serve " + (args.Subcommand ?? "status"), glyphs, ctx.Stamp);

        //every word this command prints is composed here, so the manager can report a fact without knowing how it reads
        var lines = new ServeLines(ctx.Surface(), glyphs);

        try
        {
            switch (args.Subcommand)
            {
                case "start":
                    var modelId = args.Target ?? config.DefaultModel
                        ?? throw new GattoConfigException(NeedsAModel(config));
                    var model = Model.Load(Path.Combine(home, "models"), modelId);
                    //print the exposure warning and continue, on stderr so redirecting a foreground start's log doesn't hide it
                    if (ServeArgs.ExposureWarning(model.Profile) is { } exposure)
                        Console.Error.WriteLine(exposure);
                    //the loading row is for a wait the user watches, and a foreground start already has llama-server's own log on screen
                    if (!args.Detach)
                    {
                        //the window is the server's while it runs, and Restore gives the old title back on every exit
                        var title = TerminalTitle.Deed(Console.IsOutputRedirected);
                        title?.Apply(TerminalTitle.Glyph + " llama-server");
                        try { return await manager.StartAsync(model, lines, CancellationToken.None, foreground: true); }
                        finally { title?.Restore(); }
                    }
                    {
                        using var waitLine = new TickLine(ctx.Out, ctx.Theme is not null);
                        var bytes = Gatto.Core.Acquire.ModelDiscovery.SetBytesOrNull(model.Profile.ActivePath);
                        var words = bytes is { } size ? SizeWords.Gb(size, approx: true) : null;
                        var row = LoadingLine.Over(waitLine, glyphs, ctx.Theme);
                        var detached = new ServeLines(ctx.Surface(), glyphs,
                            new StartWatch(e => row.Draw(e, model.Id, words), waitLine.Finish, words));
                        var code = await manager.StartAsync(model, detached, CancellationToken.None);
                        waitLine.Finish();
                        return code;
                    }
                case "stop":
                    //the body goes through ServeLines, so a raw write can't appear between the banner and the rows under it
                    return Stop(args, ctx, manager, lines, glyphs);
                default: //the status arm, which a bare gatto serve also reaches (ArgRouter allows nothing else)
                {
                    //the --json path skips ServeLines and the banner, a parser has to get the object alone
                    if (args.Json) return await manager.StatusJsonAsync(ctx.Out, CancellationToken.None);
                    return await manager.StatusAsync(lines, TableWidth.Of(ctx), CancellationToken.None);
                }
            }
        }
        catch (GattoConfigException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        finally
        {
            //the closing blank follows the same fact as the header above, so a json run writes none
            if (framed) ctx.Surface().Close();
        }
    }


    private static string NeedsAModel(GattoConfig config) =>
        $"gatto serve start needs a model. Pass one (gatto serve start <model>) or set defaults.{config.DefaultEndpoint}.model in gatto.json";

    //serve start --detach --json: stdout holds one object and nothing else, no header, no loading row and no closing blank
    private static async Task<int> StartJsonAsync(ParsedArgs args, CommandContext ctx)
    {
        var modelId = args.Target;
        try
        {
            GattoHome.EnsureInitialized(ctx.Home);
            var config = GattoConfig.Load(ctx.Home);
            modelId ??= config.DefaultModel ?? throw new GattoConfigException(NeedsAModel(config));
            var model = Model.Load(Path.Combine(ctx.Home, "models"), modelId);
            if (ServeArgs.ExposureWarning(model.Profile) is { } exposure)
                Console.Error.WriteLine(exposure);
            var manager = GattoApp.ManagerFor(ctx.Home, config.LlamaServer ?? "");
            var listener = new JsonStartListener();
            var code = await manager.StartAsync(model, listener, CancellationToken.None);
            //a start left loading reports no port, so the live record says which one it took
            var up = code == 0 ? manager.Running(model.Id) : null;
            ctx.Out.WriteLine(ServeStartJson.Build(model.Id, code == 0, up?.Port, up?.Pid, code == 0 ? null : listener.Error));
            return code;
        }
        catch (GattoConfigException ex)
        {
            Console.Error.WriteLine(ex.Message);
            ctx.Out.WriteLine(ServeStartJson.Build(modelId, false, null, null, ex.Message));
            return 2;
        }
        catch (Exception ex)
        {
            //the backstop still writes it to stderr and exits 1, as for a start without the flag
            ctx.Out.WriteLine(ServeStartJson.Build(modelId, false, null, null, ex.Message));
            throw;
        }
    }

    //a model or --all says which, and a bare stop acts on the one live server, asks among several, and clears the dead. a kill that failed exits 1
    private static int Stop(ParsedArgs args, CommandContext ctx, ServeManager manager, ServeLines lines, GlyphSet glyphs)
    {
        IReadOnlyList<ServeManager.StopOutcome> outcomes;
        if (args.All) outcomes = manager.StopAll(lines);
        else if (args.Target is { } id) outcomes = [manager.Stop(id, lines)];
        else
        {
            var up = manager.Running();
            IReadOnlyList<RunningInfo> chosen = up;
            if (up.Count > 1)
            {
                //no terminal to ask on, so nothing is stopped and the line names them
                if (!ctx.Interactive)
                {
                    Console.Error.WriteLine(ServeLines.NeedsAModel([.. up.Select(r => r.Model)]));
                    return 2;
                }
                var rows = up.Select(r => ServeLines.PickRow(r, glyphs)).Append(ServeLines.PickAll).ToList();
                if (ctx.Prompter(ServeLines.PickFooter)(ServeLines.PickQuestion, rows) is not int at)
                {
                    lines.NothingStopped();
                    return 0;
                }
                chosen = at < up.Count ? [up[at]] : up;
            }
            var stopped = chosen.Select(r => manager.Stop(r.Model, lines)).ToList();
            var cleared = manager.ClearDead(lines);
            if (stopped.Count == 0 && cleared.Count == 0) lines.NotServingOnStop(null);
            outcomes = [.. stopped, .. cleared];
        }
        return outcomes.Any(o => o is { Result: ServeManager.StopResult.KillFailed }) ? 1 : 0;
    }

    //stops the one server it names and starts on the port given, so a neighbour on another port is never touched. the previous model is restarted at most once
    internal static async Task<bool> SwapServerAsync(
        ServeManager manager, string stopId, int? onPort, Gatto.Roles.Models.Model? previous, Gatto.Roles.Models.Model incoming, Action<string> say,
        Gatto.Terminal.GlyphSet? glyphs, string? cannotRestore = null)
    {
        //the stop's rows go to NullServeListener, this path says what happened in its own sentence below
        manager.Stop(stopId, Gatto.Roles.Serve.NullServeListener.Instance);

        if (await ServerStart.StartAndWaitAsync(manager, incoming, say, CancellationToken.None, glyphs ?? Gatto.Terminal.GlyphSet.Unicode, onPort: onPort)
            .ConfigureAwait(false) == StartEnd.Started) return true;

        if (previous is null)
        {
            //the reason the previous model did not load comes in cannotRestore, and it is said here
            say(cannotRestore ?? NothingServingHere(stopId));
            return false;
        }

        say($"loading {previous.Id} back{(glyphs ?? Gatto.Terminal.GlyphSet.Unicode).Ellipsis}");
        if (await ServerStart.StartAndWaitAsync(manager, previous, say, CancellationToken.None, glyphs ?? Gatto.Terminal.GlyphSet.Unicode, onPort: onPort)
            .ConfigureAwait(false) == StartEnd.Started) return false;

        //with both models gone the sentence names a reboot, memory a dead process still holds is the likely cause
        say($"couldn't restart {previous.Id} either; a reboot may be needed to reclaim GPU memory.");
        return false;
    }

    //the model a failed /model swap puts back, loaded from the id the server held. a model that will not load returns the sentence to say in its place
    internal static (Gatto.Roles.Models.Model? Model, string? CannotRestore) RestoreTarget(string modelsDir, string servedId)
    {
        try { return (Gatto.Roles.Models.Model.Load(modelsDir, servedId), null); }
        catch (GattoConfigException ex)
        {
            return (null, $"couldn't load {servedId} to put it back: {ex.Message}. {NothingServingHere(servedId)}");
        }
    }

    //another server may be up on another port, so the sentence claims only this port
    private static string NothingServingHere(string id) => $"nothing is serving on this port. gatto serve start {id} when you're ready.";

    //the port of a session's address, null when it has none
    internal static int? PortOf(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) ? u.Port : null;

    //the session's server is the live record on the session's port, and only while it holds the session's model
    internal static RunningInfo? SessionServer(ServeManager manager, string? baseUrl, string modelId) =>
        PortOf(baseUrl) is int port && manager.OnPort(port) is { } up && string.Equals(up.Model, modelId, StringComparison.Ordinal)
            ? up : null;

    //the session's model's record when its server is not live and it held the session's port, for the line a lost connection says
    internal static ServeManager.DeadServer? SessionDead(ServeManager manager, string? baseUrl, string modelId) =>
        PortOf(baseUrl) is int port && manager.Dead(modelId) is { Port: var held } dead && held == port ? dead : null;

    //the exit stop acts on the session's own record and no other. anything else is handed back as nothing served, so the exit still says why nothing closed
    internal static ServeManager.StopOutcome StopSessionServer(ServeManager manager, string? baseUrl, string modelId) =>
        SessionServer(manager, baseUrl, modelId) is not null || SessionDead(manager, baseUrl, modelId) is not null
            ? manager.Stop(modelId, Gatto.Roles.Serve.NullServeListener.Instance)
            : new ServeManager.StopOutcome(ServeManager.StopResult.NotServing, null, null, null);

    //whether gatto serves this endpoint and whose window sizes the session: a folder's port, auto_serve and context count only on the endpoint gatto serves
    internal static (bool GattoServes, int? Window) ServingFor(bool servedHere, Gatto.Roles.Models.Model? model,
        EndpointConfig endpoint, string? baseUrl) =>
        servedHere && model is not null
            ? (baseUrl is not null, model.Profile.Context)
            : (false, endpoint.Context);

    //the binary a server starts with, the model's override or else the config's. a manager built only to read takes the config's own
    internal static string ServerBinaryFor(Gatto.Roles.Models.Model? model, GattoConfig config) =>
        model?.Profile.LlamaServer ?? config.LlamaServer ?? "";
}
