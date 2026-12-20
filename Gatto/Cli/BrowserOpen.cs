using System.ComponentModel;
using System.Diagnostics;
using Gatto.Terminal;

namespace Gatto.Cli;

//opens a page in the user's own browser, a program gatto starts and never bounds, and a host that cannot open one hands the url back as a row
internal static class BrowserOpen
{
    //a test's hand on the opener, carried in its own async flow so no test starts a browser, and null in production
    internal static readonly AsyncLocal<Action<string>?> OpenOverride = new();

    internal static void Open(string url, Action<string> warn)
    {
        //the shell starts whatever it is handed, so a page from a login server is opened only as an absolute web address
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || (page.Scheme != Uri.UriSchemeHttps && page.Scheme != Uri.UriSchemeHttp))
        {
            warn($"could not open the browser; open {TermText.Sanitize(url)} yourself");
            return;
        }
        if (OpenOverride.Value is { } open) { open(url); return; }
        try
        {
            var opened = Process.Start(Opener(url));
            if (OperatingSystem.IsLinux() && opened is not null) _ = SayRefused(opened, url, warn);
            else opened?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            warn($"could not open the browser; open {TermText.Sanitize(url)} yourself");
        }
    }

    //on Linux a browser writes its log to the terminal it came from and ends with it, so it gets a session of its own and no terminal
    private static ProcessStartInfo Opener(string url) => OperatingSystem.IsLinux()
        ? new ProcessStartInfo("/bin/sh", ["-c", "exec setsid xdg-open \"$1\" </dev/null >/dev/null 2>&1", "sh", url])
        : new ProcessStartInfo(url) { UseShellExecute = true };

    //xdg-open says by its exit code that it found no browser, and one that is still running has found it
    private static async Task SayRefused(Process opened, string url, Action<string> warn)
    {
        using (opened)
        {
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await opened.WaitForExitAsync(soon.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (opened.ExitCode != 0) warn($"could not open the browser; open {TermText.Sanitize(url)} yourself");
        }
    }
}
