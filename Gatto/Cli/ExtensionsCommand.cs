using System.Globalization;
using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Core.Repos;
using Gatto.Core.Tools;
using Gatto.Extensions;
using Gatto.Repl.Commands;
using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Cli;

//gatto extensions: the home's sources and their state, a panel at a console and plain rows anywhere else. it compiles nothing, so a script that hangs a launch is turned off here
internal static class ExtensionsCommand
{
    private static readonly FooterKey[] ToggleKeys = [new("Space", "on or off"), new("Esc", "close")];

    //the repository functions bound to one home and the facts of this process, the client made at the first fetch so a session that never fetches holds none
    internal static ExtensionCommands Bind(string home, TerminalFacts facts, Fetch? fetch = null, Func<bool, RemoveSession>? session = null, ArmedSources? armed = null)
    {
        RepoClient? client = null;
        var get = fetch ?? ((uri, cap, ct) => (client ??= RepoClient.Create()).GetAsync(uri, cap, ct));
        var api = int.Parse(GattoApi.HostApiVersion, CultureInfo.InvariantCulture);
        return new(
            ct => ExtensionRepos.List(home, get, api, facts.SessionVariable, facts.StdinRedirected, ct),
            () => ExtensionRepos.RepoList(home),
            (typed, ct) => ExtensionRepos.RepoAdd(home, typed, get, facts.SessionVariable, facts.StdinRedirected, ct),
            typed => ExtensionRepos.RepoRemove(home, typed, facts.SessionVariable, facts.StdinRedirected),
            () => InstalledRecord.Read(home).Unreadable ? InstalledRecord.NotRead : null)
        {
            Add = (typed, say, ct) => ExtensionRepos.Add(home, typed, get, ShippedExtensions.Extension, api, facts.SessionVariable, facts.StdinRedirected, say, ct),
            Update = (name, say, replace, ct) => ExtensionRepos.Update(home, name, get, api, facts.SessionVariable, facts.StdinRedirected, say, replace, ct),
            PlanRemove = (typed, talked) => ExtensionRepos.PlanRemove(home, typed, session?.Invoke(talked), facts.SessionVariable, facts.StdinRedirected),
            Remove = plan => ExtensionRepos.Remove(home, plan, armed),
            InstalledNames = () => ExtensionRepos.InstalledNames(home),
            Refuses = () => facts.Refuses,
        };
    }

    //the role files that name this endpoint, the default's included, a file that does not load being the launch's to report
    internal static IReadOnlyList<string> RolesNaming(string rolesDir, string endpoint)
    {
        if (!Directory.Exists(rolesDir)) return [];
        var named = new List<string>();
        foreach (var f in Directory.GetFiles(rolesDir, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (Gatto.Roles.RoleFile.Load(rolesDir, Path.GetFileNameWithoutExtension(f)).Endpoint == endpoint) named.Add(Path.GetFileName(f));
            }
            catch (Exception ex) when (ex is GattoConfigException or IOException or UnauthorizedAccessException) { }   //a broken role file names nothing here
        }
        return named;
    }

    internal static async Task<int> RunAsync(ParsedArgs args, CommandContext? context = null)
    {
        var ctx = context ?? CommandContext.Production();
        if (args.Rest is { Count: > 0 } words) return await RunWordsAsync(words, ctx);

        var glyphs = CommandBanner.GlyphsFor(ctx.Home);
        var dir = Path.Combine(ctx.Home, "extensions");
        IReadOnlyList<ExtensionView> Views() => ExtensionRows.AtRest(dir, OriginFacts.At(ctx.Home, ShippedExtensions.VettedContentHashes), OffOnDisk(ctx.Home));
        var views = Views();

        CommandBanner.WriteHeader(ctx.Out, ctx.Theme, "extensions", glyphs, stamp: ctx.Stamp);
        var cli = ctx.Surface();
        if (!ctx.Interactive || views.Count == 0)
        {
            foreach (var line in ExtensionsPanel.PlainLines(views, glyphs)) cli.Say(line);
            if (InstalledRecord.Read(ctx.Home).Unreadable) cli.Say(InstalledRecord.NotRead);
            cli.Close();
            return 0;
        }

        var facts = ctx.Terminal ?? TerminalFacts.Read();
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<SelectOption> Rows() { views = Views(); return ExtensionsPanel.Extensions(views, glyphs); }
        var fields = new PanelFields("extensions", ToggleKeys, SearchWhenLong: false, Header: ExtensionsPanel.Header,
            Subtitle: InstalledRecord.Read(ctx.Home).Unreadable ? InstalledRecord.NotRead : null,
            Under: new PanelUnder.Sentence(i => failed.GetValueOrDefault(views[i].Name)),
            OptionsNow: Rows,
            EmptyRows: [new DetailRow(ExtensionsPanel.EmptyLine, Dim: true)],
            Act: (c, i) =>
            {
                if (c != ' ') return false;
                var view = views[i];
                //a home the toggle passed and that has no gatto.json yet is scaffolded first, so the off list lands in a whole file
                if (!facts.Refuses && !File.Exists(Path.Combine(ctx.Home, "gatto.json"))) GattoHome.EnsureInitialized(ctx.Home);
                var line = ExtensionToggle.Set(null, ctx.Home, view.Name, !view.On, facts);
                if (line is not null) failed[view.Name] = line;
                else failed.Remove(view.Name);
                return true;
            });
        var spec = new SelectSpec([], null, Rows(), FooterHint: null, Numbered: false, ControlKeys: [' '], Panel: fields);
        new SelectPrompt(ctx.Screen ?? new ConsoleSurface(), ctx.Theme ?? new Theme(TermCaps.Plain), ctx.Keys ?? new ConsoleKeySource(),
            pump: null, chrome: null, glyphs: glyphs).ShowPanel(spec, clear: true);   //the header and its blank row are what stays, since the file holds what changed
        return 0;
    }

    //a usage, a refusal or a config error goes to stderr with exit 2, a failure prints its rows with exit 1
    private static async Task<int> RunWordsAsync(IReadOnlyList<string> words, CommandContext ctx)
    {
        var glyphs = CommandBanner.GlyphsFor(ctx.Home);
        var width = ctx.Interactive ? ConsoleWidth() : 0;
        //the header goes out with the first row, so a usage or a refusal that says nothing first leaves stdout empty
        CliSurface? cli = null;
        CliSurface Open()
        {
            if (cli is not null) return cli;
            CommandBanner.WriteHeader(ctx.Out, ctx.Theme, "extensions", glyphs, stamp: ctx.Stamp);
            return cli = ctx.Surface();
        }
        //a question needs a console both ways (a redirected run answers on stderr, exit 2) and opens under the header with the rich face's footer
        var ask = ctx.Interactive ? ctx.Prompter("Esc to cancel") : null;
        var face = new ExtensionFace(row => { foreach (var line in row.PlainRows(glyphs, width)) Open().Say(line); },
            ask is null ? null : (question, options) => { Open(); return ask(question, options); }, ctx.Interactive, () => false);
        var (lines, outcome) = await ExtensionVerbs.RunAsync(words, Bind(ctx.Home, ctx.Terminal ?? TerminalFacts.Read(), ctx.Fetch), glyphs,
            ExtensionVerbs.CliCommand, CancellationToken.None, width, face);
        if (outcome is RepoOutcome.Usage or RepoOutcome.Refused)
        {
            cli?.Close();
            foreach (var line in lines) Console.Error.WriteLine(line);
            return 2;
        }
        foreach (var line in lines) Open().Say(line);
        Open().Close();
        return outcome == RepoOutcome.Failed ? 1 : 0;
    }

    //zero when there is no window to ask, and a row is then never cut. the last cell stays free, since a row that fills it can break onto the next
    private static int ConsoleWidth()
    {
        try { return Console.IsOutputRedirected ? 0 : Math.Max(0, Console.WindowWidth - 1); }
        catch (IOException) { return 0; }
    }

    //the off list as gatto.json holds it, strict since this is the read a person acts on: no file is nothing off, a broken one is a config error
    internal static IReadOnlySet<string> OffOnDisk(string home)
    {
        var path = Path.Combine(home, "gatto.json");
        if (!File.Exists(path)) return new HashSet<string>(StringComparer.Ordinal);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new GattoConfigException($"gatto.json is not valid JSON: {ex.Message}"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new GattoConfigException("gatto.json must be a JSON object");
            var off = new HashSet<string>(StringComparer.Ordinal);
            if (!doc.RootElement.TryGetProperty("extensions_off", out var list)) return off;
            if (list.ValueKind != JsonValueKind.Array)
                throw new GattoConfigException("gatto.json has an \"extensions_off\" with the wrong type, it must be a list of extension names");
            foreach (var e in list.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: > 0 } n)
                    throw new GattoConfigException($"gatto.json has an \"extensions_off\" entry that is not an extension name: {e.GetRawText()}");
                off.Add(n);
            }
            return off;
        }
    }
}
