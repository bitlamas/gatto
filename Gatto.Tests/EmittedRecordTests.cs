using Gatto.Extensions;

namespace Gatto.Tests;

//the record of the DLLs this host emitted, read and written in a temp folder standing for the cache folder
public sealed class EmittedRecordTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-emitted-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Dll(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void Recorded(string path) => EmittedRecord.Write(_dir, Path.GetFileName(path), EmittedRecord.Sha256Of(File.ReadAllBytes(path)));

    private void RecordText(string text) => File.WriteAllText(Path.Combine(_dir, EmittedRecord.FileName), text);

    [Fact]
    public void NO_RECORD_HOLDS_NOTHING() =>
        Assert.False(EmittedRecord.Holds(_dir, Dll("a-0123456789ab.dll", [1, 2, 3])));

    [Fact]
    public void A_RECORD_THAT_DOES_NOT_READ_HOLDS_NOTHING()
    {
        var dll = Dll("a-0123456789ab.dll", [1, 2, 3]);
        RecordText("{");
        Assert.False(EmittedRecord.Holds(_dir, dll));
    }

    [Fact]
    public void A_RECORD_NAMING_OTHER_BYTES_HOLDS_NOTHING()
    {
        var dll = Dll("a-0123456789ab.dll", [1, 2, 3]);
        RecordText("{\"format\":1,\"emitted\":{\"a-0123456789ab.dll\":\"" + EmittedRecord.Sha256Of([9, 9, 9]) + "\"}}");
        Assert.False(EmittedRecord.Holds(_dir, dll));
    }

    [Fact]
    public void A_RECORDED_NAME_WHOSE_FILE_IS_GONE_HOLDS_NOTHING()
    {
        var dll = Dll("a-0123456789ab.dll", [1, 2, 3]);
        Recorded(dll);
        File.Delete(dll);
        Assert.False(EmittedRecord.Holds(_dir, dll));
    }

    [Fact]
    public void A_WRITE_HOLDS_THE_FILE_AT_ITS_OWN_HASH_UNTIL_ONE_BYTE_CHANGES()
    {
        var dll = Dll("a-0123456789ab.dll", [1, 2, 3]);
        Recorded(dll);
        Assert.True(EmittedRecord.Holds(_dir, dll));

        File.WriteAllBytes(dll, [1, 2, 4]);

        Assert.False(EmittedRecord.Holds(_dir, dll));
    }

    [Fact]
    public void A_SECOND_WRITE_KEEPS_THE_FIRST_NAME_WHILE_ITS_FILE_IS_THERE_AND_DROPS_IT_ONCE_DELETED()
    {
        var first = Dll("a-0123456789ab.dll", [1, 2, 3]);
        Recorded(first);
        Recorded(Dll("b-0123456789ab.dll", [4, 5, 6]));
        Assert.True(EmittedRecord.Holds(_dir, first));

        File.Delete(first);
        Recorded(Dll("c-0123456789ab.dll", [7, 8, 9]));
        Dll("a-0123456789ab.dll", [1, 2, 3]);

        Assert.False(EmittedRecord.Holds(_dir, first));
    }
}
