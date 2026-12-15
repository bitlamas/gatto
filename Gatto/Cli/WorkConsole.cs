using System.Diagnostics;
using System.Runtime.Versioning;
using Gatto.Core;
using Gatto.Roles.Audition;
using Gatto.Roles.Audition.Work;
using Gatto.Terminal;

namespace Gatto.Cli;

//the rows of a work audition: what the server's load says, then one for each turn as it ends, with a live one under them while a turn runs
[SupportedOSPlatform("windows")]
internal sealed class WorkConsole : IProgress<AuditionProgress>, IWorkScreen, IDisposable
{
    //as wide as the set's widest, the rows come one at a time and their columns line up from the first
    private static readonly int IdWidth = WorkSet.One.SelectMany(t => t.Turns).Max(t => t.Id.Length);
    private static readonly int LabelWidth = WorkSet.One.SelectMany(t => t.Turns).Max(t => t.Label.Length);

    private readonly AuditionConsole _load;
    private readonly TickLine _tick;
    private readonly GlyphSet _glyphs;
    private readonly Func<string, ReportInk, string>? _paint;
    private readonly Func<TimeSpan> _ran;
    private readonly Stopwatch _watch = new();
    private readonly object _gate = new();
    private Timer? _timer;
    private string? _running;
    private string? _unreached;
    private bool _loadSpoke;

    //ran is how long the turn on the live row has run, a test's clock or the real one
    public WorkConsole(TextWriter output, bool rich, GlyphSet glyphs, Func<string, ReportInk, string>? paint = null, Func<int>? windowWidth = null, Func<TimeSpan>? ran = null)
    {
        (_glyphs, _paint, _ran) = (glyphs, paint, ran ?? (() => _watch.Elapsed));
        _load = new AuditionConsole(output, rich, paint, windowWidth, glyphs);
        _tick = new TickLine(output, rich, paint is null ? null : s => paint(s, ReportInk.Dim), windowWidth);
    }

    private string Ink(string text, ReportInk ink) => _paint is null ? text : _paint(text, ink);

    public void Report(AuditionProgress p)
    {
        lock (_gate)
        {
            TakeDown();
            _load.Report(p);
            _loadSpoke = true;
        }
    }

    public void Unreached(string line)
    {
        lock (_gate)
        {
            _unreached = line;
            _tick.Note("  this machine's PowerShell did not reach a service on 127.0.0.1, so W4 will not run.");
            _tick.Note("  " + TermText.Sanitize(line));
            _loadSpoke = true;
        }
    }

    public void Started(WorkTurn turn, int at, int total)
    {
        lock (_gate)
        {
            TakeDown();
            //one empty row between what the load said and the turns
            if (_loadSpoke) _tick.Note("");
            _loadSpoke = false;
            if (!_tick.Rich) return;
            _running = $"  ({at + 1} of {total}) {turn.Label}{_glyphs.Ellipsis} ";
            _watch.Restart();
            Paint();
            _timer = new Timer(_ => Paint(), null, 250, 250);
        }
    }

    //nothing once the turn has ended, a tick that was already on its way finds no turn
    internal void Paint()
    {
        lock (_gate)
            if (_running is { } row) _tick.Live(row + ElapsedText.Of(_ran()));
    }

    public void Ended(IReadOnlyList<TurnRecord> turns, int at)
    {
        lock (_gate)
        {
            TakeDown();
            var turn = turns[at];
            var mark = turn.Outcome switch
            {
                WorkOutcome.Done => Ink(_glyphs.Ok, ReportInk.Ok),
                WorkOutcome.NotDone or WorkOutcome.Cut or WorkOutcome.Failed => Ink(_glyphs.Bad, ReportInk.Fail),
                _ => " ",
            };
            var took = turn.Measures is { } measured ? "  " + Ink(ElapsedText.Of(measured.Wall), ReportInk.Dim) : "";
            _tick.Note($"  {mark} {turn.Id.PadRight(IdWidth)}  {Ink(turn.Label.PadRight(LabelWidth), ReportInk.Dim)}  {TermText.Sanitize(Words(turns, at))}{took}");
        }
    }

    //a turn that did not run says why where there is a reason, the page has the shell's own line
    private string Words(IReadOnlyList<TurnRecord> turns, int at) => turns[at] is { Outcome: WorkOutcome.NotRun, Line: { } line }
        ? "not run: " + (line == _unreached ? "the shell did not reach the service" : line)
        : WorkWords.Outcome(turns, at);

    private void TakeDown()
    {
        _timer?.Dispose();
        (_timer, _running) = (null, null);
        _load.Finish();
        _tick.Finish();
    }

    //take the live row down before anything else is written
    public void Finish()
    {
        lock (_gate) TakeDown();
    }

    public void Dispose() => Finish();
}
