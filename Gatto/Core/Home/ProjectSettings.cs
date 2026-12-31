using System.Text.Json;

namespace Gatto.Core.Home;

//the one file a project keeps its settings in, read once a launch from the launch folder and from no parent. what would give more than the home gives is refused
public sealed class ProjectSettings
{
    public const string FileName = "config.json";
    private const int Format = 1;

    private static readonly string[] TopKeys = ["format", "settings", "$schema"];

    //the keys a project's file may hold, by the dotted names they have in gatto.json
    internal static readonly string[] Keys =
    [
        "theme", "glyphs", "reasoning", "alt_screen", "deny_reason", "auto_compact", "wild",
        "mouse.enabled", "mouse.wheel_lines", "mouse.copy_on_select", "on_exit.dump", "on_exit.stop_server", "inbox.pause",
        "context_files.compat", "context_files.home", "skills.list", "skills.parents",
        "memory.enabled", "memory.index_budget", "sandbox.enabled",
    ];

    //the names at the first level of settings, a section by its own name, since a dotted name written flat is no key of the file
    private static readonly string[] Names = [.. Keys.Select(k => k.Split('.')[0]).Distinct()];

    //a name written twice would be held by one reader and dropped by the other, so the file is refused
    private static readonly JsonDocumentOptions Once = new() { AllowDuplicateProperties = false };

    private readonly GattoConfig _own;
    private readonly HashSet<string> _set;

    private ProjectSettings(string path, string shown, GattoConfig own, HashSet<string> set) => (Path, Shown, _own, _set) = (path, shown, own, set);

    public string Path { get; }

    //the path as the reader's caller spells it, for every line that names the file as the source of a value
    public string Shown { get; }

    //the keys the file holds, in the order of the list above, for a row that names them
    public IReadOnlyList<string> Held => [.. Keys.Where(_set.Contains)];

    //whether the file itself holds the key, for a line that says where a value comes from
    public bool Sets(string key) => _set.Contains(key);

    //wild false in a project forbids wild for the session, which the home's own false does not
    public bool ForbidsWild => Sets("wild");

    //sandbox on from the project, named to the user as this file
    public bool TurnsSandboxOn => Sets("sandbox.enabled");

    //the home's settings with this file's laid over them. wild and the sandbox are left out, since their readers name the file as the source
    public GattoConfig Over(GattoConfig home)
    {
        T Of<T>(string key, Func<GattoConfig, T> value) => value(Sets(key) ? _own : home);
        return home with
        {
            Theme = Of("theme", c => c.Theme),
            Glyphs = Of("glyphs", c => c.Glyphs),
            Reasoning = Of("reasoning", c => c.Reasoning),
            AltScreen = Of("alt_screen", c => c.AltScreen),
            DenyReason = Of("deny_reason", c => c.DenyReason),
            AutoCompact = Of("auto_compact", c => c.AutoCompact),
            Mouse = Of("mouse.enabled", c => c.Mouse),
            WheelLines = Of("mouse.wheel_lines", c => c.WheelLines),
            CopyOnSelect = Of("mouse.copy_on_select", c => c.CopyOnSelect),
            DumpOnExit = Of("on_exit.dump", c => c.DumpOnExit),
            StopServerOnExit = Of("on_exit.stop_server", c => c.StopServerOnExit),
            InboxPause = Of("inbox.pause", c => c.InboxPause),
            ContextCompat = Of("context_files.compat", c => c.ContextCompat),
            ContextHome = Of("context_files.home", c => c.ContextHome),
            SkillsList = Of("skills.list", c => c.SkillsList),
            SkillsParents = Of("skills.parents", c => c.SkillsParents),
            MemoryEnabled = Of("memory.enabled", c => c.MemoryEnabled),
            MemoryIndexBudget = Of("memory.index_budget", c => c.MemoryIndexBudget),
        };
    }

    //where the folder's file is or would be, for a row that names it when it did not load
    public static string PathFor(string launchFolder, string home) => System.IO.Path.Combine(GattoFolder.DataFor(launchFolder, home), FileName);

    //null when the folder has no file, and null with a line to say when it has one that cannot be read. a file that was read and is wrong throws with its path, spelled by spell or whole
    public static ProjectSettings? Read(string launchFolder, string home, out string? notRead, Func<string, string>? spell = null)
    {
        notRead = null;
        var full = PathFor(launchFolder, home);
        var path = spell?.Invoke(full) ?? full;
        string text;
        try { text = File.ReadAllText(full); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex)
        {
            //the system's sentence names the file again, and the line already opens with it
            notRead = $"{path} could not be read ({ex.Message.Replace($" '{full}'", "", StringComparison.Ordinal).TrimEnd('.')}), its settings are not used";
            return null;
        }

        JsonElement root;
        try { root = JsonElement.Parse(text, Once); }
        catch (JsonException ex) { throw new GattoConfigException($"{path} is not valid JSON: {ex.Message}"); }

        if (root.ValueKind != JsonValueKind.Object) throw new GattoConfigException($"{path} must be a JSON object");
        foreach (var k in root.EnumerateObject())
            if (!TopKeys.Contains(k.Name)) throw Unknown(path, k.Name, TopKeys);
        if (!root.TryGetProperty("format", out var format)) throw new GattoConfigException($"{path} needs \"format\": {Format}");
        if (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var number) || number != Format)
            throw new GattoConfigException($"{path} has an invalid \"format\": {format.GetRawText()} — it must be {Format}");

        if (!root.TryGetProperty("settings", out var settings)) settings = JsonElement.Parse("{}");
        if (settings.ValueKind != JsonValueKind.Object)
            throw new GattoConfigException($"{path} has a \"settings\" with the wrong type — must be an object");

        var set = HeldBy(settings, path);
        var own = GattoConfig.Parse(settings, path, project: true);
        if (set.Contains("wild") && own.Wild) throw Only(path, "wild", "true", ", \"/wild always\" turns it on for this project");
        if (set.Contains("memory.enabled") && own.MemoryEnabled) throw Only(path, "memory.enabled", "true");
        if (set.Contains("sandbox.enabled") && !own.Sandbox) throw Only(path, "sandbox.enabled", "false");
        return new ProjectSettings(full, path, own, set);
    }

    //the dotted names the object holds. a section that is no object is left to the value rules, which say its type
    private static HashSet<string> HeldBy(JsonElement settings, string path)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in settings.EnumerateObject())
        {
            if (!Names.Contains(k.Name)) throw Unknown($"{path} settings", k.Name, Names);
            if (Keys.Contains(k.Name)) held.Add(k.Name);
            else if (k.Value.ValueKind == JsonValueKind.Object)
                foreach (var inner in k.Value.EnumerateObject())
                {
                    var name = $"{k.Name}.{inner.Name}";
                    if (!Keys.Contains(name)) throw Unknown($"{path} settings", name, Keys);
                    held.Add(name);
                }
        }
        return held;
    }

    private static GattoConfigException Unknown(string where, string key, string[] accepted) =>
        new($"unknown key in {where}: {key} — it accepts {string.Join(", ", accepted)}");

    private static GattoConfigException Only(string path, string key, string value, string instead = "") =>
        new($"{path} has an invalid \"{key}\": {value} — a project's file can only set it to {(value == "true" ? "false" : "true")}{instead}");
}
