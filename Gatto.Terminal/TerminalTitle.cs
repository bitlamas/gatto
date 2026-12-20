namespace Gatto.Terminal;

//the window and tab title as a deed, so a test can drive it with no console. the first Apply saves the title it found, and Restore puts that one back
public interface ITerminalTitle
{
    void Apply(string title);
    void Restore();
}

//a title is a decoration, the getter and setter both throw on hosts that have none. wrap every call, a session must not die for it
public sealed class TerminalTitle : ITerminalTitle
{
    //two hieroglyphs written as escapes (no editor or pipe can mangle a surrogate pair). worst case on a stripped install is two boxes
    public const string Glyph = "𓏲𓎨";

    public static string For(string? role) =>
        string.IsNullOrWhiteSpace(role)
            ? "gatto " + Glyph
            : "gatto " + Glyph + " " + role.Trim();

    //the cat in its box while a turn runs, two frames a second apart
    public static readonly IReadOnlyList<string> BusyFrames = ["⬕", "⬔"];

    public static string BusyFrame(long elapsedMs) => BusyFrames[(int)(elapsedMs / 1000 % BusyFrames.Count)];

    //the box always leads the tab, wherever the cat sat, so the first turn reads like every later one
    public static string Boxed(string title, string frame)
    {
        var at = title.IndexOf(Glyph, StringComparison.Ordinal);
        if (at < 0) return title;
        var rest = (title[..at].TrimEnd() + " " + title[(at + Glyph.Length)..].TrimStart()).Trim();
        return rest.Length > 0 ? frame + " " + rest : frame;
    }

    //a named session's tab is the glyph and the name, nothing else
    public static string Named(string name) => Glyph + " " + name.Trim();

    //the tab names the folder it works in, glyph first. a root has no file name, so the tab takes what is left of it once trimmed, or the root as it is, rather than nothing
    public static string Project(string cwd)
    {
        var trimmed = cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folder = Path.GetFileName(trimmed);
        return Glyph + " " + (folder.Length > 0 ? folder : trimmed.Length > 0 ? trimmed : cwd);
    }

    //only outputRedirected decides whether there's a tab to title, keep it a pure function so a test can assert it directly
    public static ITerminalTitle? Deed(bool outputRedirected) => outputRedirected ? null : new TerminalTitle();

    private string? _saved;
    private bool _applied;

    public void Apply(string title)
    {
        //check IsWindows() at runtime instead of the attribute (the analyzer sees it too, so callers need no annotation)
        if (!OperatingSystem.IsWindows()) { ApplyEscape(title); return; }
        try
        {
            if (!_applied) { _saved = Console.Title; _applied = true; }
            Console.Title = title;
        }
        catch
        {
            //a host that won't take a title is no reason to kill the session
        }
    }

    //the terminal keeps the title it had on a stack of its own, since nothing here can read it back safely. one without the stack ignores both
    private const string PushTitle = "\x1b[22;2t", PopTitle = "\x1b[23;2t";

    private void ApplyEscape(string title)
    {
        if (Environment.GetEnvironmentVariable("TERM") is null or "" or "dumb" or "linux") return;   //no window to name
        Send((_applied ? "" : PushTitle) + Escape(title));
        _applied = true;
    }

    //a folder or a session may have any name, and a control character in it would end the title and speak to the terminal
    internal static string Escape(string title) => "\x1b]2;" + string.Concat(title.Where(c => !char.IsControl(c))) + "\x07";

    private static void Send(string text)
    {
        try { new ConsoleSurface().Write(text); }
        catch (Exception) { }   //a decoration, a session must not die for it
    }

    public void Restore()
    {
        if (!_applied) return;
        _applied = false;
        if (!OperatingSystem.IsWindows()) { Send(PopTitle); return; }
        if (!OperatingSystem.IsWindows() || _saved is null) return;
        try { Console.Title = _saved; } catch { }
    }
}
