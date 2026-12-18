using Gatto.Extensions;

namespace Gatto.Tests;

//the record of the user's yes to a source no origin vouches for, read and written in a temp home
public sealed class AcceptedRecordTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-accepted-").FullName;

    private static readonly string Hash = new('a', 64);
    private static readonly string Other = new('b', 64);

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    private void RecordText(string text)
    {
        Directory.CreateDirectory(Path.Combine(_home, "extensions"));
        File.WriteAllText(AcceptedRecord.PathIn(_home), text);
    }

    [Fact]
    public void AN_ABSENT_RECORD_READS_EMPTY_AND_ACCEPTS_NOTHING()
    {
        var read = AcceptedRecord.Read(_home);

        Assert.False(read.Unreadable);
        Assert.False(read.Holds("cards", Hash));
    }

    [Fact]
    public void A_YES_HOLDS_ITS_NAME_AT_ITS_HASH_AND_AT_NO_OTHER()
    {
        AcceptedRecord.Accept(_home, "cards", Hash);

        var read = AcceptedRecord.Read(_home);
        Assert.True(read.Holds("cards", Hash));
        Assert.True(read.Holds("CARDS", Hash));
        Assert.False(read.Holds("cards", Other));
        Assert.True(read.Names("cards"));
    }

    [Fact]
    public void A_SECOND_YES_KEEPS_THE_FIRST()
    {
        AcceptedRecord.Accept(_home, "cards", Hash);
        AcceptedRecord.Accept(_home, "quill", Other);

        var read = AcceptedRecord.Read(_home);
        Assert.True(read.Holds("cards", Hash));
        Assert.True(read.Holds("quill", Other));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"format\":2,\"accepted\":{}}")]
    [InlineData("{\"format\":1,\"accepted\":{\"cards\":\"0123456789\"}}")]
    public void A_FILE_THAT_IS_NOT_FORMAT_1_IS_UNREADABLE(string text)
    {
        RecordText(text);

        var read = AcceptedRecord.Read(_home);

        Assert.True(read.Unreadable);
        Assert.False(read.Holds("cards", Hash));
    }

    [Fact]
    public void A_YES_OVER_A_RECORD_THAT_DOES_NOT_READ_REPLACES_IT()
    {
        RecordText("{");

        AcceptedRecord.Accept(_home, "cards", Hash);

        var read = AcceptedRecord.Read(_home);
        Assert.False(read.Unreadable);
        Assert.True(read.Holds("cards", Hash));
    }
}
