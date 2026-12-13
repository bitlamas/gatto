using Gatto.Core.Client;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class RunRecordTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("gatto-work-record-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private RunRecord? Back(string json)
    {
        File.WriteAllText(Path.Combine(_folder, RunRecord.FileName), json);
        return RunRecord.Read(_folder);
    }

    //two records are compared by their text, since a record compares its lists by reference
    [Fact]
    public void A_RECORD_COMES_BACK_AS_IT_WAS()
    {
        foreach (var record in new[] { WorkRecords.Whole(), WorkRecords.Stopped() })
        {
            var json = record.ToJson();
            Assert.StartsWith("{\n  \"record\": 1,\n  \"set\": 1,", json, StringComparison.Ordinal);
            Assert.Equal(json, Back(json)!.ToJson());
        }
        var back = Back(WorkRecords.Whole().ToJson())!;
        Assert.Equal(WorkRecords.Whole().Stamp, back.Stamp);
        Assert.Equal(WorkRecords.Whole().Limits, back.Limits);
        Assert.Equal(WorkRecords.Whole().Started, back.Started);
        Assert.Equal(WorkRecords.Whole().Turns.Select(t => t.Outcome), back.Turns.Select(t => t.Outcome));
        Assert.Equal(WorkRecords.Whole().Turns[0].Measures!.Errors, back.Turns[0].Measures!.Errors);
    }

    [Theory]
    [InlineData("\"record\": 1", "\"record\": 2")]
    [InlineData("\"record\": 1", "\"record\": \"1\"")]
    [InlineData("\"record\": 1,", "")]
    [InlineData("\"model\": \"kelmor-9b\",", "")]
    [InlineData("\"model\": \"kelmor-9b\"", "\"model\": null")]
    [InlineData("\"end\": \"completed\"", "\"end\": \"ended\"")]
    [InlineData("\"end\": \"completed\"", "\"end\": 0")]
    [InlineData("\"turns\": [", "\"turns\": [ 4,")]
    [InlineData("{\n  \"record\"", "{{\n  \"record\"")]
    public void A_RECORD_OF_ANOTHER_FORM_IS_NOT_READ(string written, string instead)
    {
        var json = WorkRecords.Whole().ToJson();
        Assert.NotNull(Back(json));
        Assert.Contains(written, json, StringComparison.Ordinal);
        Assert.Null(Back(json.Replace(written, instead, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"record\": 1}")]
    public void A_FILE_THAT_HOLDS_NO_RECORD_IS_NOT_READ(string text) => Assert.Null(Back(text));

    [Fact]
    public void A_FOLDER_WITH_NO_RECORD_IS_NOT_READ()
    {
        Assert.Null(RunRecord.Read(_folder));
        Assert.Null(RunRecord.Read(Path.Combine(_folder, "gone")));
        Directory.CreateDirectory(Path.Combine(_folder, RunRecord.FileName));
        Assert.Null(RunRecord.Read(_folder));
    }

    [Fact]
    public void THE_FILES_OF_A_TURN_NO_CHECK_DECIDED_HAVE_A_LINE_OF_THEIR_OWN()
    {
        Assert.Equal("the files it left were not checked", TurnRecord.DiskLine(null));
        Assert.Equal("the files it left: the task's check holds", TurnRecord.DiskLine(new WorkCheck(true, null, [], [])));
        Assert.Equal("the files it left: summary.json is not JSON", TurnRecord.DiskLine(new WorkCheck(false, "summary.json is not JSON", [], [])));
    }

    [Theory]
    [InlineData("shell", "{\"command\": \"Start-Sleep 900\\nexit 2\", \"timeout_ms\": 950000}", "Start-Sleep 900 exit 2", 950000)]
    [InlineData("shell", "{\"command\": \"Start-Sleep 900\", \"timeout_ms\": \"long\"}", "Start-Sleep 900", null)]
    [InlineData("grep", "{\"pattern\": \"a\"}", "{\"pattern\": \"a\"}", null)]
    [InlineData("shell", "{\"command\": ", "{\"command\":", null)]
    [InlineData("shell", "[]", "[]", null)]
    public void THE_CALL_THAT_RAN_TOO_LONG_IS_KEPT_AS_WRITTEN(string tool, string arguments, string text, int? timeout) =>
        Assert.Equal(new CutCall(tool, text, timeout), CutCall.Of(new ToolCall("1", tool, arguments)));
}
