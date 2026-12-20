using System.Diagnostics;
using System.Runtime.Versioning;
using Gatto.Core;
using Gatto.Core.Sandbox;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

//the two folders of a run, and what a copy of a working directory takes
[SupportedOSPlatform("windows")]
public sealed class RunPlaceTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2031, 5, 2, 10, 4, 9, TimeSpan.Zero);

    //how a label of low integrity ends, a folder's own and one a file inherits
    internal const string Low = ";;;LW)";

    private readonly string _root = Directory.CreateTempSubdirectory("gatto-place-").FullName;
    private string Home => Path.Combine(_root, "home");
    private string Parent => Path.Combine(_root, "scratch");
    private string Work => Path.Combine(_root, "work");

    public RunPlaceTests() => Directory.CreateDirectory(Work);

    public void Dispose() => RunPlace.Remove(_root);

    private RunPlace Make(string model = "kelmor-9b") => RunPlace.Make(Home, model, Started, Parent);

    private void Leave(string name, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Work, name))!);
        File.WriteAllText(Path.Combine(Work, name), text);
    }

    private static string[] Files(string folder) => [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal)];

    [Fact]
    public void A_RUN_IS_NAMED_BY_ITS_TIME_AND_ITS_MODEL_IN_SAFE_CHARACTERS()
    {
        var odd = "a/b #1%40 " + (char)0xE9;
        using var first = Make(odd);
        using var second = Make(odd);
        using var third = Make(odd);
        var name = "2031-05-02-100409-a-b--1-40--";
        Assert.Equal([name, name + "-2", name + "-3"], new[] { first, second, third }.Select(p => Path.GetFileName(p.Folder)));
        Assert.Equal(Path.Combine(Home, "audition", "work"), Path.GetDirectoryName(first.Folder));
    }

    [Fact]
    public void THE_FOLDER_A_MODEL_WORKS_IN_DOES_NOT_SAY_WHAT_THE_RUN_IS_FOR()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine("gatto", "tasks"), Path.GetRelativePath(local, RunPlace.Parent));
    }

    [Fact]
    public void WHAT_WAS_MEASURED_STAYS_AND_THE_ROOT_ALWAYS_GOES()
    {
        var (kept, gone) = (Make("a"), Make("b"));
        kept.Measured = true;
        foreach (var place in new[] { kept, gone })
        {
            place.Write("transcripts/W1.jsonl", "x");
            Directory.CreateDirectory(Path.Combine(place.Root, "W1", "work"));
            place.Dispose();
            Assert.Null(place.NotWritten);
            Assert.False(Directory.Exists(place.Root));
        }
        Assert.Equal((true, false), (Directory.Exists(kept.Folder), Directory.Exists(gone.Folder)));
    }

    //a model can mark its files read-only, and a git folder has them
    [Fact]
    public void A_READ_ONLY_FILE_GOES_TOO_AND_A_LINK_GOES_WITHOUT_ITS_TARGET()
    {
        var away = Directory.CreateDirectory(Path.Combine(_root, "away")).FullName;
        var locked = Path.Combine(away, "keep.txt");
        File.WriteAllText(locked, "x");
        File.SetAttributes(locked, FileAttributes.ReadOnly);

        Leave(Path.Combine("deep", "a.txt"));
        File.SetAttributes(Path.Combine(Work, "deep", "a.txt"), FileAttributes.ReadOnly);
        Links.Junction(Path.Combine(Work, "deep", "out"), away);
        RunPlace.Remove(Work);
        Assert.False(Directory.Exists(Work));
        Assert.Equal("x", File.ReadAllText(locked));
        Assert.True(File.GetAttributes(locked).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(locked, FileAttributes.Normal);
    }

    [Fact]
    public void A_HOME_THAT_CANT_TAKE_THE_FOLDER_REFUSES_THE_RUN()
    {
        File.WriteAllText(Home, "a file stands where the home's folder goes");
        var refused = Assert.Throws<GattoConfigException>(() => Make());
        Assert.StartsWith("the run's folder could not be made: ", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith(". Nothing was measured.", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("..", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Parent));
    }

    [Fact]
    public void A_SCRATCH_THAT_CANT_BE_MADE_LEAVES_NO_FOLDER_IN_THE_HOME()
    {
        File.WriteAllText(Parent, "a file stands where the scratch goes");
        Assert.StartsWith("the run's folder could not be made: ", Assert.Throws<GattoConfigException>(() => Make()).Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Home, "audition", "work")));
    }

    //a run killed outright leaves its root, and a live one is not a run's to take, whatever its program is called
    [Fact]
    public void THE_ROOT_OF_A_DEAD_RUN_GOES_AND_A_LIVE_ONES_STAYS()
    {
        using var other = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh", OperatingSystem.IsWindows() ? "/c pause" : "-c \"read x\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        try
        {
            string Plant(string name) => Directory.CreateDirectory(Path.Combine(Parent, name, "W1")).Parent!.FullName;
            var alive = Plant($"{other.Id}-{other.StartTime:yyyyMMddHHmmss}");
            var reused = Plant($"{other.Id}-20010101000000");
            var dead = Plant("4194303-20310502100409");
            var anothers = Plant("4194303-notes");
            using var place = Make();
            Assert.Equal([true, false, false, true], new[] { alive, reused, dead, anothers }.Select(Directory.Exists));
            Assert.True(Directory.Exists(place.Root));
        }
        finally
        {
            other.Kill();
            other.WaitForExit();
        }
    }

    [Fact]
    public void A_COPY_TAKES_EVERY_FILE_AND_FOLLOWS_NO_LINK()
    {
        Leave("a.txt");
        Leave(Path.Combine("src", "b.txt"));
        File.SetAttributes(Path.Combine(Work, "a.txt"), FileAttributes.Hidden | FileAttributes.System);
        Directory.CreateDirectory(Path.Combine(Work, "empty"));
        Links.Junction(Path.Combine(Work, "src", "loop"), Work);
        using var place = Make();
        Assert.Equal([$"{Path.Combine("src", "loop")} is a link and was not copied"], place.Keep("W1", Work, bound: 1_000));
        Assert.Null(place.NotWritten);
        var kept = Path.Combine(place.Folder, "artifacts", "W1");
        Assert.Equal(["a.txt", Path.Combine("src", "b.txt")], Files(kept));
        Assert.True(Directory.Exists(Path.Combine(kept, "empty")));
        Assert.True(File.Exists(Path.Combine(Work, "a.txt")));
        Directory.Delete(Path.Combine(Work, "src", "loop"));
    }

    [Fact]
    public void A_COPY_STOPS_AT_ITS_BOUND_AND_SAYS_WHAT_IT_TOOK()
    {
        Leave("a.txt", new string('x', 900));
        Leave(Path.Combine("b", "c.txt"), new string('x', 700));
        Leave(Path.Combine("b", "d.txt"), new string('x', 700));
        Leave("e.txt", "x");
        using var place = Make();
        Assert.Equal(["the copy of the files stopped after 1,600 bytes"], place.Keep("W1", Work, bound: 2_000));
        Assert.Equal(["a.txt", Path.Combine("b", "c.txt")], Files(Path.Combine(place.Folder, "artifacts", "W1")));
    }

    //something the model left running can hold a file, and the others are still worth keeping
    [Fact]
    public void A_FILE_THAT_IS_HELD_IS_NAMED_AND_THE_REST_IS_COPIED()
    {
        Leave("a.txt");
        Leave("b.txt");
        using var place = Make();
        using (new FileStream(Path.Combine(Work, "a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(["a.txt could not be copied"], place.Keep("W1", Work, bound: 1_000));
        Assert.Equal(["b.txt"], Files(Path.Combine(place.Folder, "artifacts", "W1")));
        Assert.Null(place.NotWritten);
    }

    [Fact]
    public void THE_FIRST_FAILED_WRITE_IS_THE_ONE_THAT_IS_TOLD()
    {
        using var place = Make();
        Directory.CreateDirectory(Path.Combine(place.Folder, "a.txt"));
        Directory.CreateDirectory(Path.Combine(place.Folder, "b.txt"));
        place.Write("a.txt", "x");
        place.Write("b.txt", "x");
        place.Write("c.txt", "x");
        Assert.Contains("a.txt", place.NotWritten, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(place.Folder, "c.txt")));
    }

    //a folder the sandbox labelled gives its label to nothing that is copied out of it
    [WindowsFact]
    public void A_COPY_OUT_OF_THE_SANDBOX_HAS_NO_LABEL()
    {
        var task = Directory.CreateDirectory(Path.Combine(_root, "task")).FullName;
        using var state = SandboxState.ForScratch(task);
        Assert.True(state.TurnOn("audition"), state.DidNotStart);
        var work = Directory.CreateDirectory(Path.Combine(task, "work")).FullName;
        File.WriteAllText(Path.Combine(work, "a.txt"), "x");
        Assert.Contains(Low, SandboxGrants.Label(Path.Combine(work, "a.txt")), StringComparison.Ordinal);
        using var place = Make();
        place.Keep("W1", work, bound: 1_000);
        Assert.DoesNotContain(Low, SandboxGrants.Label(Path.Combine(place.Folder, "artifacts", "W1", "a.txt")), StringComparison.Ordinal);
    }
}
