using System.Security.AccessControl;
using System.Security.Principal;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Terminal;

namespace Gatto.Tests;

//a project's one settings file: where it is found, what it lays over the home's settings, what it refuses, and what happens when it cannot be read
public sealed class ProjectSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-project-settings-").FullName;
    private readonly string _home;
    private readonly string _folder;

    public ProjectSettingsTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(_root, "work", "app")).FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string FileOf(string folder) => Path.Combine(folder, ".gatto", "config.json");

    private string Write(string content, string? folder = null)
    {
        var path = FileOf(folder ?? _folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Set(string settings) => Write($$"""{"format":1,"settings":{{settings}}}""");

    private ProjectSettings? Read(string? folder = null)
    {
        var read = ProjectSettings.Read(folder ?? _folder, _home, out var notRead);
        Assert.Null(notRead);
        return read;
    }

    private static GattoConfig Home(string settings = "") => Parsed("""{"endpoints":{"local":{}},"default_endpoint":"local" """ + settings + "}");

    private static GattoConfig Parsed(string json) =>
        GattoConfig.Parse(System.Text.Json.JsonDocument.Parse(json).RootElement.Clone(), "gatto.json");

    private string Refusal() => Assert.Throws<GattoConfigException>(() => ProjectSettings.Read(_folder, _home, out _)).Message;

    [Fact]
    public void A_FOLDER_WITH_NO_FILE_SETS_NOTHING_AND_SAYS_NOTHING()
    {
        Assert.Null(Read());
        Directory.CreateDirectory(Path.Combine(_folder, ".gatto"));
        Assert.Null(Read());
    }

    [Fact]
    public void THE_FILE_IS_THE_LAUNCH_FOLDER_S_OWN_AND_NO_PARENT_S()
    {
        var parent = Path.GetDirectoryName(_folder)!;
        Write("""{"format":1,"settings":{"theme":"dark"}}""", parent);

        Assert.Null(Read());
        Assert.Equal(FileOf(parent), Read(parent)!.Path);
    }

    //a folder that holds a home keeps its memory and mail in the home's profile, and its settings with them
    [Fact]
    public void IN_A_FOLDER_THAT_HOLDS_A_HOME_THE_FILE_IS_THE_PROFILE_S()
    {
        var home = Directory.CreateDirectory(Path.Combine(_folder, ".gatto")).FullName;
        File.WriteAllText(Path.Combine(home, "gatto.json"), "{}");
        Write("""{"format":1,"settings":{"theme":"dark"}}""");
        Assert.Null(ProjectSettings.Read(_folder, home, out _));

        var profile = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "profile")).FullName, "config.json");
        File.WriteAllText(profile, """{"format":1,"settings":{"theme":"light"}}""");

        Assert.Equal(profile, ProjectSettings.Read(_folder, home, out _)!.Path);
    }

    public static TheoryData<string, string, Func<GattoConfig, object?>, object?> Laid => new()
    {
        { "theme", "\"light\"", c => c.Theme, "light" },
        { "glyphs", "\"ascii\"", c => c.Glyphs, "ascii" },
        { "reasoning", "\"expanded\"", c => c.Reasoning, "expanded" },
        { "alt_screen", "false", c => c.AltScreen, false },
        { "deny_reason", "true", c => c.DenyReason, true },
        { "auto_compact", "0.6", c => c.AutoCompact, 0.6 },
        { "auto_compact", "false", c => c.AutoCompact, null },
        { "mouse.enabled", "false", c => c.Mouse, false },
        { "mouse.wheel_lines", "7", c => c.WheelLines, 7 },
        { "mouse.copy_on_select", "true", c => c.CopyOnSelect, true },
        { "on_exit.dump", "true", c => c.DumpOnExit, true },
        { "on_exit.stop_server", "true", c => c.StopServerOnExit, true },
        { "inbox.pause", "true", c => c.InboxPause, true },
        { "context_files.compat", "true", c => c.ContextCompat, true },
        { "context_files.home", "false", c => c.ContextHome, false },
        { "skills.list", "false", c => c.SkillsList, false },
        { "skills.parents", "true", c => c.SkillsParents, true },
        { "memory.enabled", "false", c => c.MemoryEnabled, false },
        { "memory.index_budget", "9000", c => c.MemoryIndexBudget, 9000 },
    };

    private static string Nested(string key, string value) =>
        key.Split('.') is [var section, var inner] ? $"{{\"{section}\":{{\"{inner}\":{value}}}}}" : $"{{\"{key}\":{value}}}";

    //the field moves and no other does, and a home that says something else is what it moves from
    [Theory]
    [MemberData(nameof(Laid))]
    public void EACH_KEY_LAYS_OVER_ITS_OWN_FIELD_AND_NO_OTHER(string key, string value, Func<GattoConfig, object?> field, object? expected)
    {
        Set(Nested(key, value));
        var home = Home();

        var file = Read()!;
        var over = file.Over(home);

        Assert.NotEqual(expected, field(home));
        Assert.Equal(expected, field(over));
        Assert.Equal([key], file.Held);
        Assert.All(Laid.Where(row => (string)row[0] != key).Select(row => (Func<GattoConfig, object?>)row[2]), other => Assert.Equal(other(home), other(over)));
        Assert.Equal((home.Wild, home.Sandbox, home.DefaultEndpoint, home.Raw), (over.Wild, over.Sandbox, over.DefaultEndpoint, over.Raw));
    }

    //wild and the sandbox are the two the launch reads from the file itself
    [Fact]
    public void EVERY_KEY_THE_FILE_TAKES_IS_LAID_OVER_OR_READ_BY_NAME() =>
        Assert.Equal(ProjectSettings.Keys.Order(StringComparer.Ordinal),
            Laid.Select(row => (string)row[0]).Concat(["wild", "sandbox.enabled"]).Distinct().Order(StringComparer.Ordinal));

    //a redirected launch resolves no theme, so the step before the first screen is held here: the record's word is the one the mode is asked for
    [Theory]
    [InlineData("dark", "light", ThemeMode.Light)]
    [InlineData("light", "dark", ThemeMode.Dark)]
    public void A_PROJECT_THEME_IS_THE_ONE_THE_FIRST_SCREEN_RESOLVES(string home, string project, ThemeMode first)
    {
        Set($$"""{"theme":"{{project}}"}""");

        var over = Read()!.Over(Home($""","theme":"{home}" """));

        Assert.Equal(first, Theme.ResolveMode(over.Theme, rich: true, () => throw new InvalidOperationException("a named theme asks the terminal nothing")));
    }

    //the more granular file stands, whatever the home says
    [Theory]
    [InlineData("false", "0.6", 0.6)]
    [InlineData("0.9", "0.6", 0.6)]
    [InlineData("0.9", "false", null)]
    public void A_PROJECT_S_AUTO_COMPACT_HOLDS_OVER_THE_HOME_S(string home, string project, double? inForce)
    {
        Set($$"""{"auto_compact":{{project}}}""");

        Assert.Equal(inForce, Read()!.Over(Home($""","auto_compact":{home}""")).AutoCompact);
    }

    [Fact]
    public void A_FILE_THAT_SETS_NOTHING_LEAVES_THE_HOME_S_VALUES()
    {
        Write("""{"$schema":"x","format":1}""");
        var home = Home(""","theme":"dark","wild":true""");

        var file = Read()!;

        Assert.Equal(home, file.Over(home));
        Assert.Empty(file.Held);
        Assert.False(file.ForbidsWild);
        Assert.False(file.TurnsSandboxOn);
    }

    [Fact]
    public void WILD_FALSE_FORBIDS_AND_SANDBOX_TRUE_TURNS_ON()
    {
        Set("""{"wild":false,"sandbox":{"enabled":true}}""");

        var file = Read()!;

        Assert.True(file.ForbidsWild);
        Assert.True(file.TurnsSandboxOn);
    }

    [Theory]
    [InlineData("""{"wild":true}""", "has an invalid \"wild\": true — a project's file can only set it to false, \"/wild always\" turns it on for this project")]
    [InlineData("""{"memory":{"enabled":true}}""", "has an invalid \"memory.enabled\": true — a project's file can only set it to false")]
    [InlineData("""{"sandbox":{"enabled":false}}""", "has an invalid \"sandbox.enabled\": false — a project's file can only set it to true")]
    [InlineData("""{"theme":"neon"}""", "has an invalid \"theme\": 'neon' — valid values are dark, light, auto")]
    [InlineData("""{"auto_compact":true}""", "has an invalid \"auto_compact\": true — must be a number 0.5–0.95, or false")]
    [InlineData("""{"memory":true}""", "has a \"memory\" with the wrong type — must be an object")]
    [InlineData("""{"mouse":{"enabled":1}}""", "mouse.enabled has the wrong type, it must be a boolean")]
    [InlineData("[]", "has a \"settings\" with the wrong type — must be an object")]
    public void A_WRONG_VALUE_IS_REFUSED_WITH_THE_FILE_S_FULL_PATH(string settings, string fault)
    {
        var path = Set(settings);

        Assert.Equal($"{path} {fault}", Refusal());
    }

    [Theory]
    [InlineData("""{"format":1,"grants":{}}""", "grants")]
    [InlineData("""{"format":1,"theme":"dark"}""", "theme")]
    public void A_TOP_KEY_IT_DOES_NOT_KNOW_IS_REFUSED_BY_NAME(string content, string key)
    {
        var path = Write(content);

        Assert.Equal($"unknown key in {path}: {key} — it accepts format, settings, $schema", Refusal());
    }

    //the keys that only a home has, and the ones that would give more than the home gives
    [Theory]
    [InlineData("""{"endpoints":{}}""", "endpoints")]
    [InlineData("""{"default_endpoint":"local"}""", "default_endpoint")]
    [InlineData("""{"defaults":{}}""", "defaults")]
    [InlineData("""{"search":{}}""", "search")]
    [InlineData("""{"extensions":{"off":[]}}""", "extensions")]
    [InlineData("""{"default_role":"coder"}""", "default_role")]
    [InlineData("""{"think":true}""", "think")]
    [InlineData("""{"inbox":{"enabled":true}}""", "inbox.enabled")]
    [InlineData("""{"sandbox":{"grants":[]}}""", "sandbox.grants")]
    [InlineData("""{"mouse":{"speed":1}}""", "mouse.speed")]
    public void A_SETTING_A_PROJECT_CANNOT_HOLD_IS_REFUSED_BY_ITS_DOTTED_NAME(string settings, string key)
    {
        var path = Set(settings);

        var offered = key.Contains('.') ? string.Join(", ", ProjectSettings.Keys) : FirstLevel;
        Assert.Equal($"unknown key in {path} settings: {key} — it accepts {offered}", Refusal());
    }

    private const string FirstLevel =
        "theme, glyphs, reasoning, alt_screen, deny_reason, auto_compact, wild, mouse, on_exit, inbox, context_files, skills, memory, sandbox";

    //a dotted name written flat would pass as known and then be refused with the keys of a home's file
    [Fact]
    public void A_DOTTED_NAME_WRITTEN_FLAT_IS_REFUSED_WITH_THE_NAMES_OF_ITS_LEVEL()
    {
        var dotted = ProjectSettings.Keys.Where(k => k.Contains('.')).ToList();

        Assert.NotEmpty(dotted);
        Assert.All(dotted, key =>
        {
            var path = Set($"{{\"{key}\":false}}");
            Assert.Equal($"unknown key in {path} settings: {key} — it accepts {FirstLevel}", Refusal());
        });
    }

    [Theory]
    [InlineData("""{"settings":{}}""", "needs \"format\": 1")]
    [InlineData("""{"format":2}""", "has an invalid \"format\": 2 — it must be 1")]
    [InlineData("""{"format":"1"}""", "has an invalid \"format\": \"1\" — it must be 1")]
    [InlineData("[]", "must be a JSON object")]
    public void A_FILE_OF_ANOTHER_SHAPE_IS_REFUSED(string content, string fault)
    {
        var path = Write(content);

        Assert.Equal($"{path} {fault}", Refusal());
    }

    [Theory]
    [InlineData("""{"format":1,"settings":{"mouse":{"enabled":false},"mouse":{"wheel_lines":5}}}""", "mouse")]
    [InlineData("""{"format":1,"settings":{"memory":{"enabled":false},"memory":{"index_budget":2500}}}""", "memory")]
    [InlineData("""{"format":1,"settings":{"wild":false},"settings":{}}""", "settings")]
    public void A_NAME_WRITTEN_TWICE_IS_REFUSED_BY_NAME(string content, string name)
    {
        var path = Write(content);

        var refusal = Refusal();

        Assert.StartsWith($"{path} is not valid JSON: ", refusal, StringComparison.Ordinal);
        Assert.Contains($"'{name}'", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_FILE_THAT_IS_NOT_JSON_IS_REFUSED()
    {
        var path = Write("{");

        Assert.StartsWith($"{path} is not valid JSON: ", Refusal(), StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_FILE_ANOTHER_PROGRAM_HOLDS_SETS_NOTHING_AND_ITS_LINE_SAYS_WHY()
    {
        var path = Set("""{"theme":"dark"}""");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Null(ProjectSettings.Read(_folder, _home, out var line));

        Assert.Equal($"{path} could not be read (The process cannot access the file because it is being used by another process), its settings are not used", line);
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_FILE_THIS_USER_MAY_NOT_READ_SETS_NOTHING_AND_ITS_LINE_SAYS_WHY()
    {
        var path = Set("""{"theme":"dark"}""");
        var file = new FileInfo(path);
        var rights = file.GetAccessControl();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        rights.AddAccessRule(deny);
        file.SetAccessControl(rights);
        try
        {
            Assert.Null(ProjectSettings.Read(_folder, _home, out var line));

            Assert.Equal($"{path} could not be read (Access to the path is denied), its settings are not used", line);
        }
        finally
        {
            rights.RemoveAccessRule(deny);
            file.SetAccessControl(rights);
        }
    }

    //something that is no file has its name
    [Fact]
    public void A_FOLDER_WITH_THE_FILE_S_NAME_IS_SAID_AND_SETS_NOTHING()
    {
        var path = Directory.CreateDirectory(FileOf(_folder)).FullName;

        Assert.Null(ProjectSettings.Read(_folder, _home, out var line));

        Assert.StartsWith($"{path} could not be read (", line, StringComparison.Ordinal);
    }
}
