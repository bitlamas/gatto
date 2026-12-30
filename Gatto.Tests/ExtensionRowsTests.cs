using Gatto.Cli;
using Gatto.Core.Loop;
using Gatto.Core.Tools;
using Gatto.Extensions;
using Gatto.Repl.Commands;
using Gatto.Repl.Prompts;

namespace Gatto.Tests;

//the /extensions rows as the folder at each view joined with the launch's ledger, built with no loop and no compile
public sealed class ExtensionRowsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-ext-rows-").FullName;
    private string Dir => Path.Combine(_home, "extensions");

    public ExtensionRowsTests() => Directory.CreateDirectory(Dir);

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private string Plant(string name, string text = "var a = 1;\n")
    {
        var path = Path.Combine(Dir, name + ".csx");
        File.WriteAllText(path, text);
        return path;
    }

    private ExtensionSource Source(string name) => ExtensionDiscovery.Discover(Dir).Single(s => s.Name == name);

    private static LoadedExtension Loaded(ExtensionSource src) =>
        new(src.Name, src, new StagedRegistrations(Array.Empty<(ITool, bool)>(), Array.Empty<(string, Func<HookPayload, Task>)>(), null));

    //a launch as LoadAll leaves it: each name seen with its hash, the off ones off, the rest loaded
    private (ExtensionLedger Ledger, List<LoadedExtension> Committed) Launch(params string[] off)
    {
        var ledger = new ExtensionLedger();
        var committed = new List<LoadedExtension>();
        foreach (var src in ExtensionDiscovery.Discover(Dir))
        {
            ledger.Seen(src.Name, ExtensionDiscovery.ContentHash(src));
            if (off.Contains(src.Name)) ledger.Off(src.Name);
            else committed.Add(Loaded(src));
        }
        return (ledger, committed);
    }

    private IReadOnlyList<ExtensionView> Rows(ExtensionLedger ledger, List<LoadedExtension> committed, ArmedSources armed,
        IReadOnlySet<string>? vetted = null, IReadOnlySet<string>? offOnDisk = null, OriginFacts? origins = null) =>
        ExtensionRows.Build(Dir, ledger, armed, committed, _ => [], _ => [], null, origins ?? OriginFacts.Vetted(vetted ?? new HashSet<string>()),
            offOnDisk ?? new HashSet<string>());

    private static ExtensionView Row(IReadOnlyList<ExtensionView> rows, string name) => Assert.Single(rows, r => r.Name == name);

    [Fact]
    public void A_LOADED_SOURCE_DELETED_ON_DISK_READS_GONE_AND_STILL_ON()
    {
        var path = Plant("cards");
        var (ledger, committed) = Launch();
        File.Delete(path);

        var row = Row(Rows(ledger, committed, new ArmedSources()), "cards");
        Assert.True(row.GoneFromDisk);
        Assert.True(row.On);
        Assert.False(row.ChangedSinceLaunch);
    }

    [Fact]
    public void A_LOADED_SOURCE_EDITED_ON_DISK_READS_CHANGED()
    {
        var path = Plant("cards");
        var (ledger, committed) = Launch();
        File.WriteAllText(path, "var b = 2;\n");

        Assert.True(Row(Rows(ledger, committed, new ArmedSources()), "cards").ChangedSinceLaunch);
    }

    //the hash folds line endings, so a file an editor saved back with CRLF and the same text is the one the launch ran
    [Fact]
    public void A_FILE_REWRITTEN_WITH_OTHER_LINE_ENDINGS_IS_NOT_CHANGED()
    {
        var path = Plant("cards", "var a = 1;\nvar b = 2;\n");
        var (ledger, committed) = Launch();
        File.WriteAllText(path, "var a = 1;\r\nvar b = 2;\r\n");

        Assert.False(Row(Rows(ledger, committed, new ArmedSources()), "cards").ChangedSinceLaunch);
    }

    [Fact]
    public void A_SOURCE_ON_DISK_THE_LAUNCH_NEVER_SAW_READS_ADDED_AND_ITS_ON_COMES_FROM_THE_FILE()
    {
        Plant("cards");
        var (ledger, committed) = Launch();
        Plant("later");
        Plant("quiet");
        var armed = new ArmedSources(["later"]);

        var rows = Rows(ledger, committed, armed, offOnDisk: new HashSet<string> { "quiet" });

        Assert.Equal(["cards", "later", "quiet"], rows.Select(r => r.Name));
        Assert.True(Row(rows, "later").AddedSinceLaunch);
        Assert.True(Row(rows, "later").On);
        Assert.False(Row(rows, "later").Loaded);
        Assert.False(Row(rows, "quiet").On);
    }

    [Fact]
    public void A_SOURCE_OFF_AT_LAUNCH_THEN_DELETED_LEAVES_THE_LIST_AND_EDITED_IS_NOT_CHANGED()
    {
        var gone = Plant("gone");
        var edited = Plant("edited");
        var (ledger, committed) = Launch("gone", "edited");
        File.Delete(gone);
        File.WriteAllText(edited, "var z = 9;\n");

        var rows = Rows(ledger, committed, new ArmedSources(["gone", "edited"]));

        Assert.DoesNotContain(rows, r => r.Name == "gone");
        Assert.False(Row(rows, "edited").ChangedSinceLaunch);
    }

    [Fact]
    public void A_REMOVED_NAME_READS_REMOVED_WHATEVER_THE_FOLDER_HOLDS()
    {
        var path = Plant("cards");
        var (ledger, committed) = Launch();
        var armed = new ArmedSources();
        armed.Remove("cards");
        File.Delete(path);
        Assert.True(Row(Rows(ledger, committed, armed), "cards").RemovedHere);

        Plant("cards");
        var row = Row(Rows(ledger, committed, armed), "cards");
        Assert.True(row.RemovedHere);
        Assert.False(row.On);
        Assert.False(row.AddedSinceLaunch);
    }

    [Fact]
    public void A_FILE_AND_A_FOLDER_OF_ONE_NAME_ARE_ONE_ROW()
    {
        Plant("twin");
        var folder = Directory.CreateDirectory(Path.Combine(Dir, "twin")).FullName;
        File.WriteAllText(Path.Combine(folder, "main.csx"), "var f = 1;\n");

        var rows = Rows(new ExtensionLedger(), [], new ArmedSources());

        Assert.Single(rows, r => r.Name == "twin");
    }

    [Fact]
    public void A_VETTED_FILE_READS_GATTO_AND_ANY_OTHER_IS_BLANK()
    {
        Plant("shipped");
        Plant("mine");
        var (ledger, committed) = Launch();

        var rows = Rows(ledger, committed, new ArmedSources(), vetted: new HashSet<string> { ExtensionDiscovery.ContentHash(Source("shipped")) });

        Assert.Equal("gatto", Row(rows, "shipped").Origin);
        Assert.Null(Row(rows, "mine").Origin);
    }

    //what runs is what the launch read, so a vetted file deleted or edited since keeps gatto as its origin
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_LOADED_VETTED_FILE_KEEPS_ITS_LAUNCH_ORIGIN_WHEN_DELETED_OR_EDITED(bool delete)
    {
        var path = Plant("shipped");
        var vetted = new HashSet<string> { ExtensionDiscovery.ContentHash(Source("shipped")) };
        var (ledger, committed) = Launch();
        if (delete) File.Delete(path);
        else File.WriteAllText(path, "var edited = 2;\n");

        Assert.Equal("gatto", Row(Rows(ledger, committed, new ArmedSources(), vetted: vetted), "shipped").Origin);
    }

    //a source that did not run loads from the folder next time, so its origin is the file on disk
    [Fact]
    public void AN_OFF_VETTED_FILE_EDITED_SINCE_LAUNCH_READS_BLANK()
    {
        var path = Plant("shipped");
        var vetted = new HashSet<string> { ExtensionDiscovery.ContentHash(Source("shipped")) };
        var (ledger, committed) = Launch("shipped");
        File.WriteAllText(path, "var edited = 2;\n");

        Assert.Null(Row(Rows(ledger, committed, new ArmedSources(["shipped"]), vetted: vetted), "shipped").Origin);
    }

    [Fact]
    public void THE_DISK_OFF_LIST_IS_READ_FROM_GATTO_JSON_AND_A_BROKEN_FILE_READS_NOTHING_OFF()
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"), """{"extensions":{"off":["a","b"]}}""");
        Assert.Equal(new HashSet<string> { "a", "b" }, ExtensionRows.OffOnDisk(_home));

        File.WriteAllText(Path.Combine(_home, "gatto.json"), "{ not json");
        Assert.Empty(ExtensionRows.OffOnDisk(_home));
    }

    [Fact]
    public void A_SOURCE_THE_LAUNCH_DID_NOT_ACCEPT_IS_ITS_OWN_STATE_AND_NEVER_ON()
    {
        Plant("late");
        var ledger = new ExtensionLedger();
        ledger.Seen("late", ExtensionDiscovery.ContentHash(Source("late")));
        ledger.Unaccepted("late");

        var row = Row(Rows(ledger, [], new ArmedSources()), "late");

        Assert.True(row.Unaccepted);
        Assert.False(row.Loaded);
        Assert.False(ExtensionsPanel.Failed(row));
        Assert.Equal(ExtensionsPanel.AskedAtLaunch, ExtensionsPanel.Sentence(row));
    }

    [Fact]
    public void A_FILE_OF_UNKNOWN_ORIGIN_ADDED_SINCE_THE_LAUNCH_IS_NOT_ACCEPTED_AND_ONE_WITH_A_YES_WAITS_FOR_THE_NEXT_LAUNCH()
    {
        var (ledger, committed) = Launch();
        Plant("late");
        Plant("kept");
        AcceptedRecord.Accept(_home, "kept", ExtensionDiscovery.ContentHash(Source("kept")));

        var rows = Rows(ledger, committed, new ArmedSources(), origins: OriginFacts.At(_home, new HashSet<string>()));

        Assert.True(Row(rows, "late").Unaccepted);
        Assert.Equal(ExtensionsPanel.AskedAtLaunch, ExtensionsPanel.Sentence(Row(rows, "late")));
        Assert.False(Row(rows, "kept").Unaccepted);
        Assert.Equal(ExtensionsPanel.OnNextLaunch, ExtensionsPanel.Sentence(Row(rows, "kept")));
    }

    [Fact]
    public void AT_REST_AN_UNACCEPTED_FILE_WEARS_NO_TICK_AND_AN_OFF_ONE_READS_OFF()
    {
        Plant("late");
        Plant("dropped");

        var rows = ExtensionRows.AtRest(Dir, OriginFacts.Vetted(new HashSet<string>()), new HashSet<string> { "dropped" });

        Assert.False(Row(rows, "late").Loaded);
        Assert.True(Row(rows, "late").Unaccepted);
        Assert.False(Row(rows, "dropped").On);
    }
}
