using System.Security.Cryptography;
using System.Text;
using Gatto.Core.Home;

namespace Gatto.Extensions;

//the extensions and role files gatto ships, written once each so a user edit survives and a deleted file stays deleted
public static class ShippedExtensions
{
    //the files under Gatto\Shipped, and the rule each one keeps

    //the shipped ask_user.csx rejects a missing or non-string field, an empty one reaches the length check, every message matches the built-in it replaced

    //the shipped web_search.csx registers its two tools with no readClass, so they still prompt, a DDG bot-check page throws rather than reading as no results

    //the manifest prefix every shipped resource has, from the csproj glob, defined once so the loader and its guards cannot drift
    internal const string ResourcePrefix = "shipped/";

    //a path relative to the gatto folder with forward slashes, to the file's bytes decoded as UTF-8
    private static readonly Dictionary<string, string> _files = LoadShipped(OperatingSystem.IsWindows());

    //read every embedded Shipped\ file, the bytes are taken verbatim and the manifest name is normalised once to a forward-slash key
    internal static Dictionary<string, string> LoadShipped(bool windows)
    {
        var asm = typeof(ShippedExtensions).Assembly;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            var key = name[ResourcePrefix.Length..].Replace('\\', '/');

            using var stream = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException(
                    $"shipped resource '{name}' is named in the manifest but could not be opened");
            using var mem = new MemoryStream();
            stream.CopyTo(mem);
            var bytes = mem.ToArray();

            map[key] = Worded(key, DecodeShipped(key, bytes), windows);
        }

        return map;
    }

    //a role is prose for a model, so off Windows its example paths are the ones that model can use. an extension is code and keeps every byte
    internal static string Worded(string key, string text, bool windows) =>
        windows || !IsRole(key) ? text : text.Replace(@"\\", "/", StringComparison.Ordinal);

    private static bool IsRole(string key) => key.StartsWith("roles/", StringComparison.Ordinal);

    //a path as a JSON string holds it, which is how a role file names one
    private static string InJson(string path) => path.Replace("\\", @"\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    //a role names the home it is in, so what the model reads is a path it can open there. an extension keeps every byte
    private static string ForHome(string relPath, string text, string spelled) =>
        IsRole(relPath) ? GattoHome.Renamed(text, InJson(GattoHome.Written), InJson(spelled)) : text;

    //the names this home may have been written under, its own and the one in the pages' record, which a copied home still has from the home it came from
    private static string[] NamesOf(string homePath) =>
        [.. new[] { GattoHome.Spelled(homePath), GuidePages.WrittenFor(homePath) }.OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)];

    //true for a copy nobody edited that is not what this program writes here: an older revision, or a role that names another home
    private static bool Outdated(string relPath, byte[] onDisk, string text, string[] names, IReadOnlySet<string> historical)
    {
        var hash = SingleFileContentHash(relPath, onDisk);
        if (hash == VettedHashFor(relPath, ForHome(relPath, text, names[0]))) return false;
        if (!IsRole(relPath)) return historical.Contains(hash);
        var shipped = VettedHashFor(relPath, text);
        var held = Encoding.UTF8.GetString(onDisk);
        return names.Select(n => VettedHashFor(relPath, GattoHome.Renamed(held, InJson(n), InJson(GattoHome.Written)))).Any(h => h == shipped || historical.Contains(h));
    }

    //bytes to canonical text, and its own method so a test can drive the BOM refusal
    internal static string DecodeShipped(string key, byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw new InvalidOperationException(
                $"shipped file '{key}' starts with a UTF-8 BOM — save it without one "
                + "(.editorconfig sets charset for Gatto/Shipped/**). A BOM changes the bytes gatto "
                + "writes and the extension's vetting hash.");

        return Encoding.UTF8.GetString(bytes);
    }

    //the shipped files keyed by their forward-slash path relative to the gatto folder
    public static IReadOnlyDictionary<string, string> Files => _files;

    //the text of the extension gatto ships under this name, null for a role file or a name it does not ship
    public static string? Extension(string name) =>
        _files.FirstOrDefault(f => Path.GetDirectoryName(f.Key) == "extensions" && Path.GetFileName(f.Key) == name + ".csx").Value;

    //hashes of earlier canonical revisions, a copy whose hash is in here is stale but unedited and safe to upgrade in place
    private static readonly string[] _historicalHashes =
    {
        //web_search.csx rev 1
        "bc6ae90a0c690bfe6c6a23a53cebbacf5d302254ca44bda726155e5e957d6925",
        //web_search.csx rev 2
        "506f3a8bb5945da7ee89db491eaa996a3910c5cb670f3ec5a6438287799f8396",
        //web_search.csx rev 3
        "c97e1490780479382036df4f0ecce197eb3dcc6cfdcea3ff6fbd2e9406ed0fe7",
        //web_search.csx rev 4
        "f359ec4db6f3d6b6046b233cd4b851651df2c0cf80658ddc3acd1fb6e55af813",
        //ask_user.csx rev 1
        "2475a86d18eae528628b0ee0c40af1f95e668bf4207dcaf76695e28a4895b8e0",
        //ask_user.csx rev 2
        "a85b293c6761f25e6bcb86afdf4ef7d1aa8f4968a911f9ab868c330e6ef4a6b8",
        //ask_user.csx rev 3
        "6220ab72ba0355c42e56da400eb6c16d9c6187c292a6f06c7fa6cec95f6fa4ed",
        //ask_user.csx rev 4
        "a9878d47e69c7162244874806f2d79353529218e9a986ee24107c95a20bf272c",
        //ask_user.csx rev 5
        "3d7e1c6bf925346044ab37c8f091a342a5554c368e88080153f303306287bf90",
        //ask_user.csx rev 6
        "3a7090326db8e0c08bf4be4063afa2b2a0be32810dc4495e61c569361b6bde62",
        //shipped .csx revisions from before the public-comment pass start here, ask_user.csx first
        "d9674d68295a1b9296b196e5d169267064318f0e10615b76de41342df2d8e39b",
        //web_search.csx, the revision before the public-comment pass
        "c765f3c0b3d26be8ac58b1760cc3bd0cf68cb86d4cdd0bb923a18fea3baf4683",
        //ask_user.csx, the revision before it declared a policy line, its description unchanged
        "71f381baac1c5a2ee2a377eb308aa431efecd92393af0123a20e5a48da3fb5bf",
        //ask_user.csx before its width alias named the terminal library, which an installed copy can no longer compile against
        "b07b989999757448219958fa71d5d913abb97340daef614812aa6fd7e7e8203a",
        //ask_user.csx while it refused a header over 32 chars
        "f8a8110df3bbc9dd4535cee47d75c70a1899815e64ee1b87334a84505efdeb6b",
        //ask_user.csx before its description and its policy line were cut to what the schema cannot say
        "9ee8205f69c0d04e4c813296350407cde6da00368eedf8aea571c57eb68c3256",
        //undo.csx as it first shipped, logging every write it did not snapshot
        "091278e7e57e17bf2bf307db403f934d1c16a3e41ff29fb0f28e95eeb5d7052d",
        //undo.csx while it logged a path outside the folder once a session
        "d799ef861f06a6114e3e2e66cfdbe48c41f34a013cce0e76604910e1613715e1",
        //undo.csx while /undo answered text alone
        "c0272134a0b119bf5d1043678f37cba7157f77f387c6bf3e7db8573e09a232f6",
        //web_search.csx while it read its search section through Config.Section, which this host no longer has
        "4c9acb8c8681dc592a8451d92fb6988736f43c0fcca8b98859fca03792ab500f",
        //ask_user.csx while it offered its tool and its line under -p, where nobody can answer
        "09718eee7ff3217f2077789a8ad0d195c68714a5102107ea42892cba322888f3",
        //cards.csx while it would write a card named default, a file gatto never loads
        "1d56f684cd3868094f6668ac49a39d96abeb41d0eafe99dff452147b4b40f469",
        //web_search.csx while web_fetch gave a page with nothing to read a size of 1 KB
        "eaad2d32fce3b0ce6029f453447545338eee62353c7b7814497480696566367f",
        //web_search.csx while it read the tavily key as apiKey, a name gatto.json now refuses
        "8c93b50793ea144c3c9781f75b571b29cc9cedfd35acc5c5da3df36fb65a4ba1",
        //web_search.csx while it knew three providers and its default chain was duckduckgo alone
        "b23446c130cae4d0395df02331ceb258488e9b3a9f961d9da468eadae6e94564",
        //web_search.csx while it called parallel at the address kept for older installs
        "03648a40fe21e11ccc1772699d966ed33f747538ad6b9bf380d5c9d3265c8a0a",
    };

    //hashes of superseded shipped revisions, an unmodified copy that matches one is safely overwritten by the current text
    public static IReadOnlyList<string> HistoricalHashes => _historicalHashes;

    private static readonly HashSet<string> _historicalSet = new(_historicalHashes, StringComparer.Ordinal);

    //the home-relative paths of shipped files still at an unmodified older revision, by EnsureWritten's test, writing nothing
    internal static IReadOnlyList<string> StaleShippedPaths(string homePath) =>
        StaleShippedPaths(homePath, Files, _historicalSet);

    //the overload where the historical set is injectable, mirroring the EnsureWritten seam
    internal static IReadOnlyList<string> StaleShippedPaths(
        string homePath, IReadOnlyDictionary<string, string> files, IReadOnlySet<string> historical)
    {
        var stale = new List<string>();
        var names = NamesOf(homePath);
        foreach (var (relPath, text) in files)
        {
            var full = Path.Combine(homePath, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && Outdated(relPath, File.ReadAllBytes(full), text, names, historical)) stale.Add(relPath);
        }
        return stale;
    }

    //the allow-list IsVetted tests against, the current canonical hashes plus every historical one
    public static IReadOnlySet<string> VettedContentHashes { get; } = ComputeVettedHashes(_files, _historicalHashes);

    private const string ManifestFileName = ".shipped";

    //true when the source's content hash is on the allow-list, so only a byte-for-byte shipped copy is vetted
    public static bool IsVetted(ExtensionSource src) => IsVettedAgainst(src, VettedContentHashes);

    //a seam so a test can vet against its own set, production always passes VettedContentHashes
    internal static bool IsVettedAgainst(ExtensionSource src, IReadOnlySet<string> vetted) =>
        vetted.Contains(ExtensionDiscovery.ContentHash(src));

    //write each shipped file once, recorded in the .shipped manifest so a deletion sticks. only an unmodified shipped copy is overwritten, everything else stays
    public static void EnsureWritten(string homePath, IReadOnlyDictionary<string, string>? files = null) =>
        EnsureWritten(homePath, files ?? Files, _historicalSet);

    //the overload where the historical set is injectable, so a test can drive the in-place upgrade against a set it picks
    internal static void EnsureWritten(
        string homePath, IReadOnlyDictionary<string, string> files, IReadOnlySet<string> historical)
    {
        var manifestPath = Path.Combine(homePath, ManifestFileName);

        var manifestLines = new List<string>();
        var manifest = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(manifestPath))
            foreach (var raw in File.ReadAllLines(manifestPath))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (manifest.Add(line)) manifestLines.Add(line);
            }

        var manifestChanged = false;
        var names = NamesOf(homePath);

        foreach (var (relPath, text) in files)
        {
            var full = Path.Combine(homePath, relPath.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(full))
            {
                if (manifest.Contains(relPath))
                    continue;                                   //shipped once and recorded in the manifest, so the user's deletion stands

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, ForHome(relPath, text, names[0]));   //first run for this file, write it and record it in the manifest
                manifest.Add(relPath);
                manifestLines.Add(relPath);
                manifestChanged = true;
                continue;
            }

            //record a file that is already on disk so a later deletion sticks on the first try
            if (manifest.Add(relPath))
            {
                manifestLines.Add(relPath);
                manifestChanged = true;
            }

            //only an unmodified old shipped copy is upgraded, a user edit stays
            if (Outdated(relPath, File.ReadAllBytes(full), text, names, historical))
                File.WriteAllText(full, ForHome(relPath, text, names[0]));
        }

        if (manifestChanged)
        {
            Directory.CreateDirectory(homePath);
            File.WriteAllText(manifestPath, string.Join('\n', manifestLines) + '\n');
        }
    }

    //all that gatto brings to a home. the manual comes last, since the roles read the home's old name from its record, and a failure in one half costs the other nothing
    internal static void EnsureHome(string homePath, Action<string, string> failed)
    {
        var rolesWritten = false;
        try { EnsureWritten(homePath); rolesWritten = true; }
        catch (Exception ex) { failed("extension", $"could not write shipped files: {ex.Message}"); }
        try { GuidePages.EnsureWritten(homePath, rolesWritten: rolesWritten); }
        catch (Exception ex) { failed("guide", $"could not write the manual's pages: {ex.Message}"); }
    }

    //build the allow-list from a file map plus the historical hashes, a seam so a test can vet without the empty production Files
    internal static IReadOnlySet<string> ComputeVettedHashes(
        IReadOnlyDictionary<string, string> files, IEnumerable<string> historical)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (relPath, text) in files)
            set.Add(VettedHashFor(relPath, text));
        foreach (var h in historical)
            set.Add(h);
        return set;
    }

    //the vetting hash of one shipped file, the single-file shape of ExtensionDiscovery.ContentHash
    internal static string VettedHashFor(string homeRelPath, string text) =>
        SingleFileContentHash(homeRelPath, Encoding.UTF8.GetBytes(text));

    //SHA-256 over the UTF-8 file name, a NUL and the bytes with line endings normalised like ContentHash does
    private static string SingleFileContentHash(string homeRelPath, byte[] fileBytes)
    {
        var fileName = Path.GetFileName(homeRelPath.Replace('\\', '/'));
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        incremental.AppendData(Encoding.UTF8.GetBytes(fileName));
        incremental.AppendData(new byte[] { 0 });
        incremental.AppendData(ExtensionDiscovery.NormalizeNewlines(fileBytes));
        return Convert.ToHexString(incremental.GetHashAndReset()).ToLowerInvariant();
    }
}
