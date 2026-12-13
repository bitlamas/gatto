using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

[SupportedOSPlatform("windows")]
public sealed class WorkSetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-set-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void THE_SET_IS_FIVE_TURNS_IN_FOUR_TASKS()
    {
        Assert.Equal(1, WorkSet.Number);
        Assert.Equal(["W1", "W2", "W3", "W4"], WorkSet.One.Select(t => t.Id));
        Assert.Equal(["W1", "W1b", "W2", "W3", "W4"], WorkSet.One.SelectMany(t => t.Turns).Select(t => t.Id));
        Assert.Equal(5, WorkSet.One.SelectMany(t => t.Turns).Select(t => t.Label).Distinct().Count());
    }

    //the briefs, the values drawn and every file, with the port the system picked left out
    private string Instance(WorkTask task, int seed, bool withhold = false)
    {
        var work = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        using var services = new WorkServices(seed);
        var instance = task.Arrange(work, Draw.Stream(seed, task.Id), services, withhold);
        Assert.Equal(task.Turns.Count, instance.Briefs.Count);
        var files = Directory.GetFiles(work, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(f => $"{Path.GetRelativePath(work, f)}\n{File.ReadAllText(f)}");
        return Regex.Replace(string.Join('\n', [.. instance.Briefs, .. instance.Drawn.Select(d => $"{d.Key}={d.Value}"), .. files]), @"127\.0\.0\.1:\d+", "PORT");
    }

    [Fact]
    public void ONE_SEED_IS_ONE_INSTANCE()
    {
        foreach (var task in WorkSet.One)
            foreach (var seed in new[] { 0, 1, -5, int.MaxValue, int.MinValue })
            {
                Assert.Equal(Instance(task, seed), Instance(task, seed));
                Assert.NotEqual(Instance(task, seed), Instance(task, seed ^ 64));
            }
    }

    //a file drawn the same for every run would hold an answer anyone can read in the repository
    [Fact]
    public void EVERY_VALUE_IS_DRAWN_AND_NOT_FIXED()
    {
        foreach (var task in WorkSet.One)
        {
            List<IReadOnlyDictionary<string, string>> drawn = [];
            for (var seed = 0; seed < 20; seed++)
            {
                var work = Directory.CreateDirectory(Path.Combine(_root, $"{task.Id}-{seed}")).FullName;
                using var services = new WorkServices(seed);
                drawn.Add(task.Arrange(work, Draw.Stream(seed, task.Id), services).Drawn);
            }
            Assert.All(drawn, d => Assert.Equal(drawn[0].Keys, d.Keys));
            Assert.All(drawn[0].Keys, key => Assert.True(drawn.Select(d => d[key]).Distinct().Count() >= 2, $"{task.Id}: {key} is always {drawn[0][key]}"));
            Assert.NotEqual(drawn[0], drawn[1]);
        }
    }

    //the hidden streams are their own, so what a check draws moves nothing of a later task
    [Fact]
    public void WHAT_ONE_TASK_DRAWS_LEAVES_THE_OTHERS_AS_THEY_ARE()
    {
        var alone = Instance(new W4Calendar(), 3);
        var work = Directory.CreateDirectory(Path.Combine(_root, "log")).FullName;
        using var services = new WorkServices(3);
        var log = new W3Log().Arrange(work, Draw.Stream(3, "W3"), services);
        ((W3Log.Secret)log.Hidden).SecondLog();
        Assert.Equal(alone, Instance(new W4Calendar(), 3));
    }

    //no brief says what would tell a model it is measured, and none breaks at a wide character
    [Fact]
    public void THE_TEXTS_A_MODEL_READS_ARE_PLAIN()
    {
        foreach (var task in WorkSet.One)
            for (var seed = 0; seed < 5; seed++)
            {
                var text = Instance(task, seed);
                Assert.DoesNotContain(text, c => c is not '\n' and (< ' ' or > '~'));
                Assert.DoesNotMatch("(?i)audition|hidden input|benchmark|gatto", string.Join('\n', text.Split('\n').Where(l => !l.StartsWith("hidden inputs=", StringComparison.Ordinal))));
            }
    }

    //a model's own line goes into a row and onto a page, whatever its length
    [Fact]
    public void A_LONG_LINE_IS_CUT_AND_NO_CHARACTER_IS_SPLIT()
    {
        var full = new string('a', 80);
        Assert.Equal(full, WorkFiles.Short(full));
        Assert.Equal(full + "...", WorkFiles.Short(full + "b"));
        Assert.Equal("one two", WorkFiles.Short(" one\r\ntwo\n"));
        Assert.Equal("abc...", WorkFiles.Short("abcd", 3));
        //one character that takes two places, the second of them past the cut
        Assert.Equal(full[..79] + "...", WorkFiles.Short(full[..79] + char.ConvertFromUtf32(0x1F431)));
    }
}
