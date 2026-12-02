using System.Text.Json;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Extensions;
using Gatto.Repl.Commands;
using Gatto.Repl.Prompts;
using Gatto.Terminal;

namespace Gatto.Cli;

//gatto extensions: the home's sources and their state, a panel at a console and plain rows anywhere else. it compiles nothing, so a script that hangs a launch is turned off here
internal static class ExtensionsCommand
{
    internal const string Usage = "gatto extensions takes no argument";

    private static readonly FooterKey[] ToggleKeys = [new("Space", "on or off"), new("Esc", "close")];

    internal static Task<int> RunAsync(ParsedArgs args, CommandContext? context = null)
    {
        if (args.Rest is { Count: > 0 })
        {
            Console.Error.WriteLine(Usage);
            return Task.FromResult(2);
        }

        var ctx = context ?? CommandContext.Production();
        var glyphs = CommandBanner.GlyphsFor(ctx.Home);
        var dir = Path.Combine(ctx.Home, "extensions");
        IReadOnlyList<ExtensionView> Views() => ExtensionRows.AtRest(dir, ShippedExtensions.VettedContentHashes, OffOnDisk(ctx.Home));
        var views = Views();

        CommandBanner.WriteHeader(ctx.Out, ctx.Theme, "extensions", glyphs, stamp: ctx.Stamp);
        var cli = ctx.Surface();
        if (!ctx.Interactive || views.Count == 0)
        {
            foreach (var line in ExtensionsPanel.PlainLines(views, glyphs)) cli.Say(line);
            cli.Close();
            return Task.FromResult(0);
        }

        var facts = ctx.Terminal ?? TerminalFacts.Read();
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<SelectOption> Rows() { views = Views(); return ExtensionsPanel.Extensions(views, glyphs); }
        var fields = new PanelFields("extensions", ToggleKeys, SearchWhenLong: false, Header: ExtensionsPanel.Header,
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
        return Task.FromResult(0);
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
