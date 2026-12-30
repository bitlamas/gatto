using System.Text;
using System.Text.RegularExpressions;

namespace Gatto.Core.Home;

//the manual as text files, carried in the program and written into the home for the guide role to read. they are gatto's own words, so its copy always wins
internal static partial class GuidePages
{
    //the folder in the home, and the role that reads it
    internal const string Name = "guide";

    private const string ResourcePrefix = "guide/";

    //the list of what was written, so a launch that has nothing to write opens this one file and no page
    private const string RecordName = ".written";

    private static IReadOnlyDictionary<string, string>? _pages;

    //each page's text by its file name, read at the first use, since most launches write none
    internal static IReadOnlyDictionary<string, string> Pages => _pages ??= Load();

    //a name the compiler takes from the program's own bytes, so another build is another name
    private static string Build => typeof(GuidePages).Module.ModuleVersionId.ToString("N");

    //the pages by their names in the program, which opens none
    private static IEnumerable<string> Resources => typeof(GuidePages).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal));

    private static Dictionary<string, string> Load()
    {
        var asm = typeof(GuidePages).Assembly;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Resources)
        {
            using var stream = asm.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"the page '{name}' is named in the program and could not be opened");
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            map[name[ResourcePrefix.Length..]] = reader.ReadToEnd();
        }
        return map;
    }

    //a path in a page that starts at the home, the home's name and then each folder after it
    [GeneratedRegex(@"~\\\.gatto(?![\w-]|\.\w)((?:\\[\w.<>*-]*)*)")]
    private static partial Regex HomePath();

    //a page for this home: the paths in it name the home it is in, with this system's separator
    internal static string Worded(string text, string spelled) =>
        HomePath().Replace(text, m => spelled + m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar));

    //the home the pages were last written for as they spell it, null before the first time. a home copied from another still holds the other's name here
    internal static string? WrittenFor(string home)
    {
        var record = Path.Combine(home, Name, RecordName);
        try { return File.Exists(record) ? File.ReadLines(record).Skip(1).FirstOrDefault() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }   //another launch may be writing it, and the caller has files of its own to write
    }

    //writes every page when the program or the home's name changed or a page is missing or cut, and nothing otherwise. a file the user put beside them stays
    internal static void EnsureWritten(string home, IReadOnlyDictionary<string, string>? pages = null, string? build = null, bool rolesWritten = true)
    {
        var folder = Path.Combine(home, Name);
        var record = Path.Combine(folder, RecordName);
        string[] head = [build ?? Build, GattoHome.Spelled(home)];
        var was = File.Exists(record) ? File.ReadAllLines(record) : [];
        if (was.Length == head.Length + (pages?.Count ?? Resources.Count()) && was.Take(head.Length).SequenceEqual(head) && AllThere(folder, was.Skip(head.Length))) return;

        Directory.CreateDirectory(folder);
        var rows = new List<string>();
        foreach (var (name, text) in (pages ?? Pages).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var bytes = Encoding.UTF8.GetBytes(Worded(text, head[1]));
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            rows.Add(Row(name, bytes.Length));
        }
        //a page this program no longer has goes, by its bare name alone, since the record is a file anyone can edit
        var kept = rows.Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in was.Skip(head.Length).Select(NameOf).Where(n => n.EndsWith(".md", StringComparison.Ordinal) && Path.GetFileName(n) == n && !kept.Contains(n)))
            File.Delete(Path.Combine(folder, gone));
        if (!rolesWritten && was.Length > 1) head[1] = was[1];   //a role still names the old home, and only this record can say which one that was
        //last, so a run that stopped halfway is done again at the next launch
        File.WriteAllText(record, string.Join('\n', [.. head, .. rows]) + '\n');
    }

    private static string Row(string name, long length) => $"{length} {name}";

    private static string NameOf(string row) => row[(row.IndexOf(' ') + 1)..];

    //one listing answers for all of them, no page is opened
    private static bool AllThere(string folder, IEnumerable<string> rows)
    {
        var there = new DirectoryInfo(folder).EnumerateFiles("*.md").Select(f => Row(f.Name, f.Length)).ToHashSet(StringComparer.Ordinal);
        return rows.All(there.Contains);
    }
}
