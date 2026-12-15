using System.ComponentModel;
using System.Diagnostics;
using Gatto.Roles.Audition.Work;

namespace Gatto.Cli;

//opens the page of the run that just ended in the user's own browser, and no other file
internal static class PageOpen
{
    //a test's hand on the opener, carried in its own async flow so no test starts a browser, and null in production
    internal static readonly AsyncLocal<Action<string>?> OpenOverride = new();

    //folder is the run's, as the runner gave it. a page that does not open is told by its path
    internal static void Open(string path, string folder, Action<string> row)
    {
        var page = Path.GetFullPath(path);
        //the shell starts whatever it is handed, so anything but the page itself is refused
        if (page != Path.GetFullPath(Path.Combine(folder, ReportPage.FileName)) || !File.Exists(page))
        {
            row(Shown(path));
            return;
        }
        if (OpenOverride.Value is { } open) { open(page); return; }
        try
        {
            using var opened = Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { row(Shown(path)); }
    }

    private static string Shown(string path) => PathWords.Home(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
}
