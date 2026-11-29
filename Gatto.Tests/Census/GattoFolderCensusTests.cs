namespace Gatto.Tests.Census;

//only GattoFolder spells the project folder's name as a literal, and GattoHome for the home's own
public class GattoFolderCensusTests
{
    private const string Literal = "\".gatto\"";

    private static readonly string[] Owners = ["GattoFolder.cs", "GattoHome.cs"];

    private static bool Spells(string source) => SourceTree.WithoutComments(source).Contains(Literal, StringComparison.Ordinal);

    [Fact]
    public void ONLY_GATTO_FOLDER_AND_GATTO_HOME_SPELL_THE_FOLDERS_NAME()
    {
        var offenders = SourceTree.ProductionFiles()
            .Where(p => !Owners.Contains(Path.GetFileName(p)) && Spells(File.ReadAllText(p)))
            .Select(p => Path.GetFileName(p))
            .Order()
            .ToArray();

        Assert.True(offenders.Length == 0,
            "the gatto folder's name has another home: " + string.Join(", ", offenders) + ". Name it through GattoFolder instead.");
    }

    //the absence check proves nothing until the pattern finds the literal where it lives
    [Fact]
    public void THE_CENSUS_FINDS_THE_LITERAL_IN_ITS_TWO_HOMES()
    {
        foreach (var owner in Owners)
            Assert.True(Spells(File.ReadAllText(SourceTree.ProductionFiles().Single(p => Path.GetFileName(p) == owner))), owner);
    }

    //a join planted into a real file is found, so the comment stripper keeps the strings the census reads
    [Fact]
    public void A_PLANTED_JOIN_IS_FOUND()
    {
        var real = File.ReadAllText(SourceTree.ProductionFiles().Single(p => Path.GetFileName(p) == "MemoryDir.cs"));

        Assert.False(Spells(real));
        Assert.True(Spells(real + "\nstatic class Planted { static string P(string x) => Path.Combine(x, \".gatto\"); }\n"));
    }
}
