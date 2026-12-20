namespace Gatto.Core.Home;

//the desktop's keyring service on the session bus. GNOME's starts by itself when asked, and KDE's is known to the bus under names of its own until it runs
internal static class KeyringService
{
    internal enum State
    {
        Answers,    //the service runs or may be there, so the tool's own words are the ones to show
        Started,    //gatto started it, ask again
        NoScreen,   //KDE's is installed and needs a desktop to open
        None,
    }

    internal delegate (int Exit, string Out, string Err)? Runner(string tool, string[] args, string? input, TimeSpan patience);

    private const string Common = "org.freedesktop.secrets";

    //the newest first, and the two after it are older releases
    private static readonly string[] Kde = ["org.kde.secretservicecompat", "org.kde.kwalletd6", "org.kde.kwalletd5"];

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    internal static State Open(Runner run) =>
        Bus(run, PathTool.Find) is { } ask ? Open(ask, HasScreen(), Thread.Sleep) : State.Answers;

    internal static State Open(Func<string[], string?> ask, bool screen, Action<int> wait)
    {
        bool Runs() => ask(["NameHasOwner", Common])?.Contains("true", StringComparison.Ordinal) == true;
        if (Runs()) return State.Answers;
        var known = ask(["ListActivatableNames"]) ?? "";
        var installed = Kde.Where(n => known.Contains(n, StringComparison.Ordinal)).ToList();
        //a keyring the bus can start under the common name is installed, and it failed for a reason of its own
        if (installed.Count == 0) return known.Contains(Common, StringComparison.Ordinal) ? State.Answers : State.None;
        if (!screen) return State.NoScreen;   //it ends at once there, and the bus would only say that it did
        foreach (var name in installed)
        {
            if (ask(["StartServiceByName", name]) is null) continue;
            //the bus answers when the service takes its own name, a moment before it takes the common one
            for (var i = 0; i < 20; i++)
            {
                if (Runs()) return State.Started;
                wait(100);
            }
        }
        return State.Answers;   //it runs and gives no answer, as a wallet turned off in its settings does, so the tool's own words are the ones to show
    }

    private static bool HasScreen() =>
        Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 };

    //busctl comes with systemd and gdbus with GLib, which secret-tool itself needs, so one of the two is nearly always there
    internal static Func<string[], string?>? Bus(Runner run, Func<string, string?> find)
    {
        const string Name = "org.freedesktop.DBus", Path = "/org/freedesktop/DBus";
        if (find("busctl") is { } busctl)
            return ask => Said(run(busctl, ["--user", "call", Name, Path, Name, ask[0], .. Typed(ask)], null, Patience));
        if (find("gdbus") is { } gdbus)
            return ask => Said(run(gdbus, ["call", "--session", "--dest", Name, "--object-path", Path, "--method", $"{Name}.{ask[0]}", .. ask[1..], .. ask[0] == "StartServiceByName" ? ["0"] : Array.Empty<string>()], null, Patience));
        return null;

        static string[] Typed(string[] ask) => ask switch
        {
            ["StartServiceByName", var name] => ["su", name, "0"],
            [_, var name] => ["s", name],
            _ => [],
        };
        static string? Said((int Exit, string Out, string Err)? r) => r is (0, var said, _) ? said : null;
    }
}
