using System.Text;

namespace Gatto.Core.Home;

public static class GattoHome
{
    public static string Resolve() =>
        Environment.GetEnvironmentVariable("GATTO_HOME") is { Length: > 0 } h
            ? h
            : Usual();

    //the home of a gatto that is told no other
    internal static string Usual() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gatto");

    //the home as gatto's own files name it, which each home's copy says in its own words
    internal static readonly string Written = Path.Combine("~", ".gatto");

    //a home as a person writes it, ~ and the rest when it is in the user's folder, else the whole path. a tool opens this one, so the case has to be the disk's
    internal static string Spelled(string home, string? profile = null) =>
        UnderProfile(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)), profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), PathCase.Comparison);

    //a path under the user's folder as ~ and the rest, the way a shell spells it. anything outside it, or the folder's own letters run on (you2), stays whole
    internal static string UnderProfile(string path, string profile, StringComparison rule = StringComparison.OrdinalIgnoreCase)
    {
        if (path.Length == 0 || profile.Length == 0) return path;
        var root = profile.TrimEnd('\\', '/');
        if (root.Length == 0 || !path.StartsWith(root, rule)) return path;   //a user whose folder is the root of the disk has nothing to shorten
        if (path.Length == root.Length) return "~";
        return path[root.Length] is '\\' or '/' ? "~" + path[root.Length..] : path;
    }

    //a text with one name of a home put in the place of another. it matches where the name ends, so a folder whose name only starts the same stays
    internal static string Renamed(string text, string from, string to)
    {
        if (from == to || from.Length == 0) return text;
        var sb = new StringBuilder(text.Length);
        for (var at = 0; ;)
        {
            var hit = text.IndexOf(from, at, StringComparison.Ordinal);
            if (hit < 0) return at == 0 ? text : sb.Append(text, at, text.Length - at).ToString();
            var end = hit + from.Length;
            sb.Append(text, at, hit - at).Append(NameEndsAt(text, end) ? to : from);
            at = end;
        }
    }

    //a name goes on through letters, digits, _ and -, and through a dot that has one of them behind it
    private static bool NameEndsAt(string text, int i)
    {
        static bool Goes(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';
        if (i >= text.Length) return true;
        return !Goes(text[i]) && !(text[i] == '.' && i + 1 < text.Length && Goes(text[i + 1]));
    }

    //no default model and no local base_url, so a fresh home is unconfigured and each model's own port decides, with $schema first so a reader finds it on line one
    private const string StarterConfig = """
        {
          "$schema": "./gatto.schema.json",
          "endpoints": {
            "local": {}
          },
          "default_endpoint": "local"
        }
        """;

    //scaffolds the directories, the starter config and the schema, and never writes a home GATTO.md
    public static void EnsureInitialized(string homePath)
    {
        OwnerOnly.CreateFolder(homePath);
        foreach (var sub in new[] { "sessions", "extensions", "models", "roles" })
            Directory.CreateDirectory(Path.Combine(homePath, sub));
        var cfgPath = Path.Combine(homePath, "gatto.json");
        if (!File.Exists(cfgPath))
            OwnerOnly.WriteText(cfgPath, StarterConfig);

        //the schema is overwritten whenever it differs from the embedded copy, unlike gatto.json, since gatto's own documentation has nothing worth preserving
        var schemaPath = Path.Combine(homePath, ConfigSchema.FileName);
        if (!File.Exists(schemaPath) || File.ReadAllText(schemaPath) != ConfigSchema.Text)
            File.WriteAllText(schemaPath, ConfigSchema.Text);
    }
}
