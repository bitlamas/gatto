using System.Text.RegularExpressions;

namespace Gatto.Tests.Census;

//every host gatto's own code names in an https literal, pinned, so a new outbound host shows in a diff beside the code that reaches it
public sealed class OutboundHostCensusTests
{
    private static readonly string[] Hosts =
    [
        "api.firecrawl.dev",
        "api.github.com",
        "api.tavily.com",
        "github.com",
        "huggingface.co",
        "lite.duckduckgo.com",
        "mcp.exa.ai",
        "raw.githubusercontent.com",
        "search.parallel.ai",
    ];

    //the files whose literal is the bare scheme, a prefix tested or joined with a host the user typed, so it names no host of gatto's
    private static readonly string[] BarePrefix =
    [
        "Cli/Setup/SetupFlow.Download.cs",
        "Cli/Setup/Tui/TypedDoor.cs",
        "Repl/Render/TranscriptItem.cs",
        "Roles/Serve/LlamaAssetSteering.cs",
    ];

    private static readonly Regex Url = new(@"https://([A-Za-z0-9.-]*)", RegexOptions.CultureInvariant);

    private static IEnumerable<(string File, string Host)> Found() =>
        SourceTree.ProductionFiles().Concat(SourceTree.ScriptsUnder("Shipped"))
            .SelectMany(f => SourceTree.StringLiterals(SourceTree.Read(f))
                .SelectMany(l => Url.Matches(l).Select(m => (File: f, Host: m.Groups[1].Value.ToLowerInvariant()))));

    private static string Rel(string f) =>
        string.Join('/', Path.GetRelativePath(Path.Combine(SourceTree.RepoRoot(), "Gatto"), f).Split(Path.DirectorySeparatorChar));

    [Fact]
    public void EVERY_HOST_IN_AN_HTTPS_LITERAL_IS_ON_THE_PINNED_LIST()
    {
        var hosts = Found().Where(x => x.Host.Length > 0).Select(x => x.Host).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Hosts, hosts);
    }

    [Fact]
    public void A_LITERAL_THAT_NAMES_NO_HOST_SITS_ONLY_IN_THE_PINNED_FILES()
    {
        var files = Found().Where(x => x.Host.Length == 0).Select(x => Rel(x.File)).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(BarePrefix, files);
    }
}
