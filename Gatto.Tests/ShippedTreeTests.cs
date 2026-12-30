using System.Security.Cryptography;
using System.Text;
using Gatto.Extensions;

namespace Gatto.Tests;

//the nine shipped files are real files under Gatto/Shipped, and these pins hold their exact bytes
public class ShippedTreeTests
{
    //the vetted hash folds newlines, so the byte and sha columns are what catch a line-ending change
    private static readonly Dictionary<string, (string VettedHash, int Bytes, string Sha)> Pins =
        new(StringComparer.Ordinal)
        {
            ["extensions/ask_user.csx"] =
                ("29333e4da565dab0b21f8892b6e5d1b142eb86207aee13153b093961ab9c4349",
                 6790, "28a86c20c76c376f6ecd52a2e58529e472b9f8a468f5ac6d6111809e5fa8a02c"),
            ["extensions/web_search.csx"] =
                ("d2e7cde6553838a141f6dcf088d15871c2da2b8d698262e288604762877b7b74",
                 20651, "b73f837530ba11b5ddfe41265afeecd0a0cc225f1924f130d67def0b1789c8ba"),
            ["extensions/cards.csx"] =
                ("93a8babecd5747e6f343e0b4cc3cc3bcf111acdf81d4cba8889732316ba044ad",
                 9028, "0edeefefbed2e9dddb7855634e2f452d086b5a894a5c1a8378ad4f9aa4022606"),
            ["extensions/undo.csx"] =
                ("fb109ce1147a4bbcaa4409f1023d009de7127a92234dddf5453a668a69458100",
                 29931, "0f57ad240e70a67a97c586f0aa1faafd9e48d9368da650aa507798ed7e029e99"),
            ["roles/guide.json"] =
                ("99a873bd4b65995f7f19feb6e9bf4a3e708328ccca580a8f273d3675cc7f6f69",
                 1500, "2705306c64976a755489e64ebb42ee8e209f8165bd95ecb540fb1f732be3f3c5"),
            ["roles/raw.json"] =
                ("ca3121440f2b159c3e9f633dfc675995e470e11c1831b7b921e6b640090b4c41",
                 16, "02cf45d5dc440c228801dcf7378a19136ed3e7315a6fd291ff34bff644d957ee"),
            ["roles/reader.json"] =
                ("e26016e8190407def9ad443a853769c58cabc12164f169b9fec4db969b60ecdb",
                 558, "91e4db30021727408aace52357029744517e0eb92342e1caf727d8236088f447"),
            ["roles/researcher.json"] =
                ("f31374940c37b8204a8b463153182c9a27ca5a0b8a50edddcb620243fbcce903",
                 641, "18584edef8e6fd80362ecf9e28e07a5e60a8b44a93810f88f138e79e6204cd5f"),
            ["roles/reviewer.json"] =
                ("bc2cad97f49f1a8f75fd7a7aa8bec1c1f9e3da47f1a80c87a3d96515e99ff34f",
                 958, "25c005204d78c499cdd44d0c3381413b2ccf076b90037d57d3e8ebab70901ad5"),
        };

    [Fact]
    public void RAW_JSON_IS_ONE_KEY_AND_A_FINAL_LF_AND_LOADS_RAW()
    {
        Assert.Equal("{ \"raw\": true }\n", ShippedExtensions.Files["roles/raw.json"]);
        var dir = Directory.CreateTempSubdirectory("gatto-raw-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "raw.json"), ShippedExtensions.Files["roles/raw.json"]);
            Assert.True(Gatto.Roles.RoleFile.Load(dir, "raw").Raw);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    //guide, raw, reader, researcher and reviewer are the role files a home receives, the seven gatto once shipped are gone from the tree
    [Fact]
    public void THE_FIVE_SHIPPED_ROLES_ARE_GUIDE_RAW_READER_RESEARCHER_AND_REVIEWER() =>
        Assert.Equal(["roles/guide.json", "roles/raw.json", "roles/reader.json", "roles/researcher.json", "roles/reviewer.json"],
            ShippedExtensions.Files.Keys.Where(k => k.StartsWith("roles/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());

    [Fact]
    public void SHIPPED_KEYS_ARE_EXACTLY_THESE()
    {
        //the assertion is exact equality, since any file dropped in that folder ships as a default
        Assert.Equal(
            Pins.Keys.OrderBy(k => k, StringComparer.Ordinal),
            ShippedExtensions.Files.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    //an installed copy written before the description and policy cut still runs vetted, so the revision before it stays in the set
    [Fact]
    public void THE_ASK_USER_REVISION_BEFORE_THE_PREFIX_CUT_STAYS_VETTED() =>
        Assert.Contains("9ee8205f69c0d04e4c813296350407cde6da00368eedf8aea571c57eb68c3256", ShippedExtensions.VettedContentHashes);

    //a home keeps its installed copy, one that knows three providers alone or one that also looks for the tavily key under a name the config refuses
    [Theory]
    [InlineData("api_key")]
    [InlineData("apiKey")]
    public void AN_INSTALLED_WEB_SEARCH_OF_AN_EARLIER_GATTO_IS_REPLACED_AT_LAUNCH(string keyName)
    {
        const string key = "extensions/web_search.csx";
        var home = Directory.CreateTempSubdirectory("gatto-shipped-").FullName;
        try
        {
            ShippedExtensions.EnsureWritten(home);
            var path = Path.Combine(home, "extensions", "web_search.csx");
            var before = File.ReadAllText(Path.Combine(Census.SourceTree.RepoRoot(), "Gatto.Tests", "Fixtures", "web_search-pre-keyless.csx"));
            File.WriteAllText(path, before.Replace("api_key", keyName, StringComparison.Ordinal));
            Assert.Equal([key], ShippedExtensions.StaleShippedPaths(home));

            ShippedExtensions.EnsureWritten(home);

            Assert.Equal(ShippedExtensions.Files[key], File.ReadAllText(path));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    //the files as they are in the tree, which is what Windows writes. off Windows a role's example paths differ
    private static readonly Dictionary<string, string> Tree = ShippedExtensions.LoadShipped(windows: true);

    [Fact]
    public void SHIPPED_HASHES_ARE_UNCHANGED_BY_THE_MOVE()
    {
        foreach (var (key, pin) in Pins)
            Assert.Equal(pin.VettedHash,
                ShippedExtensions.VettedHashFor(key, Tree[key]));
    }

    [Fact]
    public void SHIPPED_BYTES_ARE_UNCHANGED_BY_THE_MOVE()
    {
        foreach (var (key, pin) in Pins)
        {
            var bytes = Encoding.UTF8.GetBytes(Tree[key]);
            Assert.Equal(pin.Bytes, bytes.Length);
            Assert.Equal(pin.Sha, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
    }

    [Fact]
    public void A_BOM_IN_A_SHIPPED_FILE_IS_REFUSED_BY_NAME()
    {
        //the loader refuses a BOM but not an unlisted resource, so catching a stray file is this suite's job
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("// hi")).ToArray();

        var ex = Assert.Throws<InvalidOperationException>(
            () => ShippedExtensions.DecodeShipped("extensions/ask_user.csx", withBom));
        Assert.Contains("extensions/ask_user.csx", ex.Message, StringComparison.Ordinal);
        Assert.Contains("BOM", ex.Message, StringComparison.Ordinal);

        //the same bytes without the BOM decode fine, so the guard is about the BOM alone
        Assert.Equal("// hi", ShippedExtensions.DecodeShipped("extensions/ask_user.csx",
            Encoding.UTF8.GetBytes("// hi")));
    }

    [Fact]
    public void EVERY_EXTENSION_KEY_IS_FLAT()
    {
        //only a flat key is vetted, since the hash feeds the path before the bytes, and a nested file would load unvetted
        foreach (var key in ShippedExtensions.Files.Keys.Where(
            k => k.StartsWith("extensions/", StringComparison.Ordinal)))
            Assert.Equal(1, key.Count(c => c == '/'));
    }

    [Fact]
    public void NO_SHIPPED_TEXT_CARRIES_A_BOM()
    {
        foreach (var (key, text) in ShippedExtensions.Files)
            Assert.False(text.StartsWith('﻿'), $"{key} carries a BOM");
    }
}
