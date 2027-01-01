using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Roles.Serve;

namespace Gatto.Cli.Diagnose;

//gatto doctor, read-only, with the client its checks read through
internal static class DoctorCommand
{
    //read-only, so a missing home is left for the checks to report. the HttpClient here is real, and the tests drive Doctor with their own probes. internal so a test can drive it with its own records, the dispatch line above stays uncovered
    internal static async Task<int> RunDoctorAsync(
        CommandContext? context = null, DoctorProbes? outside = null)
    {
        var ctx = context ?? CommandContext.Production();
        var probes = outside ?? DoctorProbes.Production;
        var home = ctx.Home;
        var cwd = Environment.CurrentDirectory;
        using var http = DoctorClient(probes.Transport);
        //the running-server rows read through ServeManager.Running, which never spawns. an unreadable config leaves it null, and the config checks report that
        Func<IReadOnlyList<Gatto.Roles.Serve.RunningInfo>>? running = null;
        var configTheme = "auto";
        try
        {
            var cfgForServe = GattoConfig.Load(home);
            configTheme = cfgForServe.Theme;
            var mgr = new ServeManager(home, cfgForServe.LlamaServer ?? "");
            running = () => mgr.Running();
        }
        catch (GattoConfigException) { } //doctor's config checks own this failure

        //colour follows stdout alone, doctor never reads a key. an unloadable config keeps the auto theme, so a broken gatto.json cannot stop doctor
        var theme = ctx.Theme;
        //the header without its closing blank, the line with the two folders sits right under it
        ctx.Out.WriteLine();
        ctx.Out.WriteLine(CommandBanner.HeaderLine(theme, "doctor", CommandBanner.GlyphsFor(ctx.Home), ctx.Stamp));
        var code = await new Doctor(http, runningServers: running, theme: theme,
            //the update check runs on a diagnostic's budget, 1s whole exchange and 500ms to connect
            checkUpdate: probes.CheckUpdate,
            width: ctx.Interactive ? TableWidth.Of(ctx) : 0)
            .RunAsync(home, cwd, ctx.Out, CancellationToken.None);
        ctx.Surface().Close();   //the frame's closing row, paired with the header above it
        return code;
    }

    //the client the doctor reads through carries no timeout, each check holds its own deadline (internal so a test can read it)
    internal static HttpClient DoctorClient(HttpMessageHandler transport) =>
        new(transport) { Timeout = Timeout.InfiniteTimeSpan };
}
