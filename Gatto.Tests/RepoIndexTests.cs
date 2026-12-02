using System.Text;
using Gatto.Core.Repos;
using Gatto.Repl.Commands;
using Gatto.Terminal;

namespace Gatto.Tests;

//index.json read rule by rule, every rule with the row it leaves
public class RepoIndexTests
{
    private static readonly string Sha = new('a', 64);

    private static IndexRead Read(string json) => RepoIndex.Parse(Encoding.UTF8.GetBytes(json));

    private static string Entry(string name = "quill", string? sha = null, string api = "10", string? description = "\"writes\"", string? licence = "\"MIT\"") =>
        "{\"name\":" + (name.StartsWith('{') || name.StartsWith('[') || name is "1" or "null" ? name : "\"" + name + "\"")
        + ",\"sha256\":\"" + (sha ?? Sha) + "\",\"api\":" + api
        + (description is null ? "" : ",\"description\":" + description)
        + (licence is null ? "" : ",\"licence\":" + licence) + "}";

    private static string Index(params string[] entries) => "{\"format\":1,\"extensions\":[" + string.Join(",", entries) + "]}";

    [Fact]
    public void A_GOOD_ENTRY_READS_WITH_ITS_FIELDS()
    {
        var r = Read(Index(Entry(sha: new string('A', 64))));
        Assert.Null(r.Failure);
        var e = Assert.Single(r.Entries);
        Assert.Equal(new IndexEntry("quill", "writes", "MIT", 10, Sha), e);
        Assert.Empty(r.NotRead);
    }

    [Fact]
    public void A_BYTE_ORDER_MARK_IS_READ_PAST() =>
        Assert.Single(RepoIndex.Parse([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Index(Entry()))]).Entries);

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"extensions\":[]}")]
    [InlineData("{\"format\":1}")]
    [InlineData("{\"format\":1,\"extensions\":{}}")]
    public void A_SHAPE_THAT_IS_NO_INDEX_IS_NOT_VALID(string json) =>
        Assert.Equal(new IndexFailure(IndexFailureKind.NotValid), Read(json).Failure);

    [Theory]
    [InlineData("2", "2")]
    [InlineData("\"one\"", "one")]
    [InlineData("1.5", "1.5")]
    public void ANOTHER_FORMAT_IS_NAMED_WITH_ITS_VALUE(string format, string shown) =>
        Assert.Equal(new IndexFailure(IndexFailureKind.Format, shown), Read("{\"format\":" + format + ",\"extensions\":[]}").Failure);

    [Fact]
    public void MORE_ENTRIES_THAN_THE_CAP_IS_TOO_MANY()
    {
        Assert.Null(Read(Index([.. Enumerable.Range(0, RepoIndex.MaxEntries).Select(i => Entry("e" + i))])).Failure);
        Assert.Equal(new IndexFailure(IndexFailureKind.TooMany),
            Read(Index([.. Enumerable.Range(0, RepoIndex.MaxEntries + 1).Select(i => Entry("e" + i))])).Failure);
    }

    [Fact]
    public void AN_EMPTY_LIST_READS_AND_OFFERS_NOTHING()
    {
        var r = Read(Index());
        Assert.Null(r.Failure);
        Assert.Empty(r.Entries);
    }

    [Theory]
    [InlineData("Quill", RepoIndex.RuleName)]
    [InlineData("qu-ill", RepoIndex.RuleName)]
    [InlineData("", RepoIndex.RuleName)]
    [InlineData("con", RepoIndex.RuleDevice)]
    [InlineData("prn", RepoIndex.RuleDevice)]
    [InlineData("aux", RepoIndex.RuleDevice)]
    [InlineData("nul", RepoIndex.RuleDevice)]
    [InlineData("com0", RepoIndex.RuleDevice)]
    [InlineData("lpt9", RepoIndex.RuleDevice)]
    public void A_NAME_THAT_BREAKS_A_RULE_IS_LEFT_OUT_WITH_ITS_RULE(string name, string rule)
    {
        var r = Read(Index(Entry(name), Entry("kept")));
        Assert.Equal(["kept"], r.Entries.Select(e => e.Name));
        Assert.Equal(new EntryNotRead(name, rule), Assert.Single(r.NotRead));
    }

    [Fact]
    public void SIXTY_FOUR_IS_THE_LONGEST_NAME()
    {
        Assert.Single(Read(Index(Entry(new string('a', 64)))).Entries);
        Assert.Equal(RepoIndex.RuleName, Assert.Single(Read(Index(Entry(new string('a', 65)))).NotRead).Rule);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("null")]
    public void A_NAME_THAT_IS_NO_TEXT_IS_NAMED_BY_ITS_POSITION(string name) =>
        Assert.Equal(new EntryNotRead("entry 2", RepoIndex.RuleName), Assert.Single(Read(Index(Entry("kept"), Entry(name))).NotRead));

    [Fact]
    public void AN_ENTRY_THAT_IS_NO_OBJECT_IS_NAMED_BY_ITS_POSITION() =>
        Assert.Equal(new EntryNotRead("entry 1", RepoIndex.RuleNotObject), Assert.Single(Read(Index("\"quill\"")).NotRead));

    [Theory]
    [InlineData("abc")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void A_SHA_THAT_IS_NOT_64_HEX_IS_LEFT_OUT(string sha) =>
        Assert.Equal(RepoIndex.RuleSha, Assert.Single(Read(Index(Entry(sha: sha))).NotRead).Rule);

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"10\"")]
    public void AN_API_THAT_IS_NOT_A_WHOLE_NUMBER_OF_1_OR_MORE_IS_LEFT_OUT(string api) =>
        Assert.Equal(RepoIndex.RuleApi, Assert.Single(Read(Index(Entry(api: api))).NotRead).Rule);

    [Fact]
    public void A_DESCRIPTION_OR_LICENCE_THAT_IS_NO_TEXT_IS_LEFT_OUT()
    {
        Assert.Equal(RepoIndex.RuleDescription, Assert.Single(Read(Index(Entry(description: "3"))).NotRead).Rule);
        Assert.Equal(RepoIndex.RuleLicence, Assert.Single(Read(Index(Entry(licence: "[]"))).NotRead).Rule);
    }

    [Fact]
    public void AN_ABSENT_DESCRIPTION_AND_LICENCE_STILL_READ()
    {
        var e = Assert.Single(Read(Index(Entry(description: null, licence: null))).Entries);
        Assert.Equal("", e.Description);
        Assert.Null(e.Licence);
    }

    [Fact]
    public void BOTH_ENTRIES_OF_A_NAME_HELD_TWICE_ARE_LEFT_OUT_AND_COUNTED()
    {
        var r = Read(Index(Entry("quill"), Entry("kept"), Entry("quill")));
        Assert.Equal(["kept"], r.Entries.Select(e => e.Name));
        Assert.Equal([new EntryNotRead("quill", RepoIndex.RuleTwice), new EntryNotRead("quill", RepoIndex.RuleTwice)], r.NotRead);
    }

    [Fact]
    public void A_FIELD_OVER_THE_CHARACTER_BOUND_IS_CUT()
    {
        var e = Assert.Single(Read(Index(Entry(description: "\"" + new string('d', RepoIndex.MaxChars + 10) + "\""))).Entries);
        Assert.Equal(RepoIndex.MaxChars, e.Description.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NO_LICENCE_READS_AS_NO_LICENCE_STATED(string? licence) =>
        Assert.Equal("no licence stated", RepoText.Licence(licence, GlyphSet.Unicode));

    [Fact]
    public void A_LICENCE_OF_FORMAT_CHARACTERS_ALONE_READS_AS_NO_LICENCE_STATED() =>
        Assert.Equal("no licence stated", RepoText.Licence(char.ConvertFromUtf32(0x202E) + char.ConvertFromUtf32(0x200B) + char.ConvertFromUtf32(0xE0001), GlyphSet.Unicode));
}
