using System.Runtime.Versioning;
using Gatto.Core.Client;
using Gatto.Core.Tools;

namespace Gatto.Roles.Audition.Work;

//one question put to the model. a task asks one or two in the same conversation
internal sealed record WorkTurn(string Id, string Label);

//one self-contained piece of work: gatto writes the material, the model works in the folder, gatto reads the folder
[SupportedOSPlatform("windows")]
internal abstract class WorkTask
{
    public abstract string Id { get; }
    public abstract IReadOnlyList<WorkTurn> Turns { get; }

    //withhold leaves the drawn values out of what the model reads, a run that still passes then knew them from elsewhere. no command sets it
    public abstract WorkInstance Arrange(string work, Draw draw, WorkServices services, bool withhold = false);

    public abstract Task<WorkCheck> CheckAsync(WorkInstance instance, int turn, string work,
        IReadOnlyList<ChatMessage> turnMessages, CheckShell shell, CancellationToken ct);
}

//a brief per turn, the values drawn for the record, and what decides the check, which is in memory alone while the model can act
internal sealed record WorkInstance(IReadOnlyList<string> Briefs, IReadOnlyDictionary<string, string> Drawn, object Hidden);

//everything the check read is in Found, and Notes decide nothing. a model's script that failed in the shell is DidNotRun, a wrong answer is not
internal sealed record WorkCheck(bool Done, string? FailedLine, IReadOnlyList<string> Found, IReadOnlyList<string> Notes,
    IReadOnlyList<FailureShape>? Shapes = null, IReadOnlyDictionary<string, string>? Files = null, bool DidNotRun = false);

//what a task gets from its run: the run's other streams, and the calendar, which Dispose closes however the task ended
internal sealed class WorkServices(Int128 seed, TimeProvider? clock = null) : IDisposable
{
    public CalendarService? Calendar { get; private set; }

    public Draw Stream(string name) => Draw.Stream(seed, name);

    public CalendarService StartCalendar(IReadOnlyList<string> people, IReadOnlyList<CalendarEvent> events, string token, Draw ids) =>
        Calendar = new CalendarService(people, events, token, ids, clock: clock);

    public void Dispose() => Calendar?.Dispose();
}

//a generated file, which tells where each part of it landed. lines are counted from 1
internal sealed class SourceText(string name)
{
    private readonly List<string> _lines = [];

    public string Name => name;
    public int Lines => _lines.Count;
    public string Text => string.Join('\n', _lines) + "\n";

    public (int First, int Last) Add(string text)
    {
        var first = _lines.Count + 1;
        _lines.AddRange(text.ReplaceLineEndings("\n").Split('\n'));
        return (first, _lines.Count);
    }

    public int LineOf(string line) => _lines.IndexOf(line) + 1;
}

//the files a check takes from the model's hand
internal static class WorkFiles
{
    //the text past any byte-order mark (Windows PowerShell writes one), or why there is none. the reason holds no path, it goes on a page made to be shown
    public static (string? Text, string? Why) Read(string work, string name)
    {
        try { return (File.ReadAllText(Path.Combine(work, name)), null); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (null, $"{name} is not in the working directory"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"{name} could not be read"); }
    }

    //what a model wrote, on one line and cut to a length a row can hold
    public static string Short(string text, int length = 80)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > length ? line[..ToolArgs.SafeCut(line, length)] + "..." : line;
    }

    //false when something still holds it
    public static bool Remove(string work, string name)
    {
        var path = Path.Combine(work, name);
        try
        {
            if (!File.Exists(path)) return !Directory.Exists(path);
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
