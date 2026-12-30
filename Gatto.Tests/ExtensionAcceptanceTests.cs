using System.Security.Cryptography;
using Gatto.Cli;
using Gatto.Core;
using Gatto.Core.Home;
using Gatto.Core.Repos;
using Gatto.Extensions;
using static Gatto.Cli.ExtensionAcceptance;

namespace Gatto.Tests;

//the launch's question for each source no origin vouches for, answered by a scripted asker in a temp home
public sealed class ExtensionAcceptanceTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-accept-").FullName;
    private readonly List<string> _said = [];
    private readonly List<(string Name, bool Changed)> _asked = [];

    private string Folder => Path.Combine(_home, "extensions");
    private string Config => Path.Combine(_home, "gatto.json");

    private const string Endpoint = "\"endpoints\":{\"local\":{}},\"default_endpoint\":\"local\"";

    public ExtensionAcceptanceTests()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Config, "{" + Endpoint + "}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    private string Plant(string name, string text = "var a = 1;\n")
    {
        var path = Path.Combine(Folder, name + ".csx");
        File.WriteAllText(path, text);
        return path;
    }

    private ExtensionSource Source(string name) => ExtensionDiscovery.Discover(Folder).Single(s => s.Name == name);

    private Func<ExtensionSource, bool, Answer> Answering(Answer answer) => (src, changed) =>
    {
        _asked.Add((src.Name, changed));
        return answer;
    };

    private static Answer Never(ExtensionSource src, bool changed) => throw new InvalidOperationException($"{src.Name} was asked");

    private Resolved Resolve(Func<ExtensionSource, bool, Answer>? ask, IReadOnlySet<string>? off = null) =>
        ExtensionAcceptance.Resolve(_home, off ?? new HashSet<string>(), ask, _said.Add);

    [Fact]
    public void A_SOURCE_OF_UNKNOWN_ORIGIN_IS_ASKED_ONCE_AND_A_YES_IS_RECORDED_AT_ITS_HASH()
    {
        Plant("late");

        var first = Resolve(Answering(Answer.Load));

        var src = Source("late");
        Assert.Equal([("late", false)], _asked);
        Assert.True(first.Accepts(src));
        Assert.True(AcceptedRecord.Read(_home).Holds("late", ExtensionDiscovery.ContentHash(src)));
        Assert.True(Resolve(Never).Accepts(src));
    }

    [Fact]
    public void A_NO_PUTS_THE_NAME_IN_THE_OFF_LIST_AND_IS_NOT_ASKED_AGAIN()
    {
        Plant("late");

        var first = Resolve(Answering(Answer.TurnOff));

        Assert.Contains("late", ExtensionRows.OffOnDisk(_home));
        Assert.Equal(["late"], first.TurnedOff);
        Assert.False(first.Accepts(Source("late")));
        Assert.False(Resolve(Never, ExtensionRows.OffOnDisk(_home)).Accepts(Source("late")));
    }

    [Fact]
    public void ESC_LEAVES_IT_UNLOADED_WRITES_NOTHING_AND_THE_NEXT_LAUNCH_ASKS()
    {
        Plant("late");

        var first = Resolve(Answering(Answer.Later));

        Assert.False(first.Accepts(Source("late")));
        Assert.False(File.Exists(AcceptedRecord.PathIn(_home)));
        Assert.Empty(ExtensionRows.OffOnDisk(_home));
        Resolve(Answering(Answer.Later));
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public void WITH_NOBODY_TO_ASK_EACH_UNACCEPTED_SOURCE_IS_SKIPPED_WITH_ONE_LINE_AND_NOTHING_IS_WRITTEN()
    {
        Plant("a");
        Plant("b");

        var resolved = Resolve(null);

        Assert.Equal([Skipped("a"), Skipped("b")], _said);
        Assert.False(File.Exists(AcceptedRecord.PathIn(_home)));
        Assert.False(resolved.Accepts(Source("a")));
        Assert.False(resolved.Accepts(Source("b")));
    }

    [Fact]
    public void A_SHIPPED_FILE_AND_AN_OFF_SOURCE_ARE_NOT_ASKED()
    {
        Plant("ask_user", ShippedExtensions.Extension("ask_user")!);
        Plant("dropped");

        var resolved = Resolve(Never, new HashSet<string> { "dropped" });

        Assert.True(resolved.Accepts(Source("ask_user")));
        Assert.Empty(_said);
    }

    [Fact]
    public void A_FILE_INSTALLED_FROM_A_REPOSITORY_STILL_ADDED_IS_NOT_ASKED()
    {
        var path = Plant("quill");
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.True(InstalledRecord.Write(_home, e => e["quill"] = new Installed("someone/tools", sha)));
        File.WriteAllText(Config, "{" + Endpoint + ",\"extensions\":{\"repos\":[\"someone/tools\"]}}");

        Assert.True(Resolve(Never).Accepts(Source("quill")));
    }

    [Fact]
    public void AN_ACCEPTED_SOURCE_WHOSE_BYTES_CHANGE_IS_ASKED_AGAIN_AS_CHANGED()
    {
        var path = Plant("late");
        Resolve(Answering(Answer.Load));
        File.WriteAllText(path, "var b = 2;\n");

        Resolve(Answering(Answer.Later));

        Assert.Equal([("late", false), ("late", true)], _asked);
    }

    [Fact]
    public void A_RECORD_THAT_DOES_NOT_READ_ACCEPTS_NOTHING_SAYS_SO_ONCE_AND_THE_FIRST_YES_REPLACES_IT()
    {
        File.WriteAllText(AcceptedRecord.PathIn(_home), "{");
        Plant("a");
        Plant("b");

        Resolve(Answering(Answer.Load));

        Assert.Equal([AcceptedRecord.NotRead], _said);
        var read = AcceptedRecord.Read(_home);
        Assert.False(read.Unreadable);
        Assert.True(read.Holds("a", ExtensionDiscovery.ContentHash(Source("a"))));
        Assert.True(read.Holds("b", ExtensionDiscovery.ContentHash(Source("b"))));
    }

    [Fact]
    public void A_RECORD_THAT_DOES_NOT_READ_IS_NOT_NAMED_WHEN_NO_SOURCE_NEEDS_IT()
    {
        File.WriteAllText(AcceptedRecord.PathIn(_home), "{");
        Plant("ask_user", ShippedExtensions.Extension("ask_user")!);

        Resolve(Never);

        Assert.Empty(_said);
    }

    [Fact]
    public void THE_BYTES_ARE_READ_AGAIN_AT_THE_LOAD()
    {
        var path = Plant("late");
        var resolved = Resolve(Answering(Answer.Load));

        File.WriteAllText(path, "var b = 2;\n");

        Assert.False(resolved.Accepts(Source("late")));
    }

    [Fact]
    public void A_YES_THAT_CANNOT_BE_RECORDED_STILL_LOADS_THIS_LAUNCH_AND_SAYS_SO()
    {
        Directory.CreateDirectory(AcceptedRecord.PathIn(_home));
        Plant("late");

        var resolved = Resolve(Answering(Answer.Load));

        Assert.True(resolved.Accepts(Source("late")));
        Assert.Contains(_said, s => s.StartsWith(NotRecorded("late", "")[..^1], StringComparison.Ordinal));
    }

    [Fact]
    public void THE_FIRST_ROW_IS_NO_AND_EACH_ROW_HAS_ITS_ANSWER()
    {
        Assert.Equal([No, Yes], Options);
        Assert.Equal(Answer.TurnOff, Of(0));
        Assert.Equal(Answer.Load, Of(1));
        Assert.Equal(Answer.Later, Of(null));
        Assert.Equal(Answer.Later, Of(2));
    }

    [Fact]
    public void A_NO_THAT_CANNOT_BE_RECORDED_IS_STILL_OFF_THIS_LAUNCH_AND_SAYS_SO()
    {
        Plant("late");
        File.Delete(Config);
        var why = Assert.Throws<GattoConfigException>(() => GattoConfigWriter.SetExtensionOff(_home, "late", off: true)).Message;

        var resolved = Resolve(Answering(Answer.TurnOff));

        Assert.Equal(["late"], resolved.TurnedOff);
        Assert.False(resolved.Accepts(Source("late")));
        Assert.Equal([OffNotRecorded("late", why)], _said);
    }
}
