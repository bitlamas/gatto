using System.Text;

namespace Gatto.Cli.Install;

//how a Linux terminal finds gatto: a link in ~/.local/bin, and one line in the shell's startup file where that folder is not on the PATH. nothing here needs a superuser
internal sealed record LinuxPath(string Home, string? SearchPath, string? Shell, string? ZshFolder = null, string? ConfigFolder = null)
{
    //what the removal looks for, so a line the user wrote is never taken out
    private const string Mark = " #added by gatto";
    private const string PosixLine = "export PATH=\"$HOME/.local/bin:$PATH\"" + Mark;
    private const string FishLine = "set -gx PATH $HOME/.local/bin $PATH" + Mark;

    public static LinuxPath Here() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
        Variable("PATH"), Variable("SHELL"), Variable("ZDOTDIR"), Variable("XDG_CONFIG_HOME"));

    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public string Bin => Path.Combine(Home, ".local", "bin");
    public string Link => Path.Combine(Bin, "gatto");

    private string Bash => Path.Combine(Home, ".bashrc");
    private string Zsh => Path.Combine(ZshFolder ?? Home, ".zshrc");
    private string Fish => Path.Combine(ConfigFolder ?? Path.Combine(Home, ".config"), "fish", "conf.d", "gatto.fish");
    private string Profile => Path.Combine(Home, ".profile");

    //the file the user's own shell reads in every new terminal, and null for a shell that reads none gatto knows
    public string? StartupFile => Path.GetFileName(Shell) switch
    {
        "bash" => Bash, "zsh" => Zsh, "fish" => Fish,
        null or "sh" or "dash" or "ash" or "ksh" or "mksh" => Profile,
        _ => null,
    };

    //a terminal opened from this one looks in the folder already, or will once it reads the line
    public bool NeedsLine => !OnPath && !(StartupFile is { } file && HasLine(file));

    private bool OnPath => (SearchPath ?? "").Split(':').Any(p => p.Length > 1 && p.TrimEnd('/') == Bin);

    //whether a new terminal runs the gatto of this folder
    public bool Finds(string dir) => LinksTo(dir) && !NeedsLine;

    //what is there to take away, each with the name the uninstall map gives it. the shell may have changed since, so every startup file is read
    public IReadOnlyList<(string What, string Where)> Entries(string dir) =>
        [.. LinksTo(dir) ? [("the gatto command", Link)] : Array.Empty<(string, string)>(),
         .. WithLine().Select(f => ("the line gatto added", f))];

    private IEnumerable<string> WithLine() => new[] { Bash, Zsh, Fish, Profile }.Distinct(StringComparer.Ordinal).Where(HasLine);

    private bool LinksTo(string dir)
    {
        try { return new FileInfo(Link).LinkTarget == SelfInstall.ExeIn(dir); }
        catch (Exception) { return false; }   //an unreadable link is not known to be gatto's
    }

    //null when a new terminal will find it, else the sentence that says what is in the way
    public string? Add(string dir)
    {
        try
        {
            if (!LinksTo(dir))
            {
                //a file or a link that is there already is the user's, whatever it runs
                if (File.Exists(Link) || Directory.Exists(Link) || new FileInfo(Link).LinkTarget is not null)
                    return $"{Link} was there already and is not this gatto, so it was left as it is";
                Directory.CreateDirectory(Bin);
                File.CreateSymbolicLink(Link, SelfInstall.ExeIn(dir));
            }
        }
        catch (Exception ex) { return $"couldn't make the command {Link}: {ex.Message}"; }

        if (!NeedsLine) return null;
        if (StartupFile is not { } file) return $"gatto does not know the startup file of {Path.GetFileName(Shell)}. Put {Bin} on your PATH yourself";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var before = File.Exists(file) ? File.ReadAllBytes(file) : [];
            var line = (file == Fish ? FishLine : PosixLine) + "\n";
            File.AppendAllText(file, before is [.., not (byte)'\n'] ? "\n" + line : line);   //appended, so a failure leaves what the user wrote
            return null;
        }
        catch (Exception ex) { return $"couldn't add a line to {file}: {ex.Message}. Put {Bin} on your PATH yourself"; }
    }

    //takes away the link and the line, and leaves every other byte of a startup file as it was
    public string? Remove(string dir)
    {
        try { if (LinksTo(dir)) File.Delete(Link); }
        catch (Exception ex) { return $"couldn't remove {Link}: {ex.Message}"; }
        foreach (var file in WithLine().ToList())
            try
            {
                var was = File.ReadAllBytes(file);
                var kept = Encoding.Latin1.GetBytes(string.Join('\n', Encoding.Latin1.GetString(was).Split('\n').Where(l => !IsLine(l))));
                if (file == Fish && kept.Length == 0) { File.Delete(file); continue; }   //a file that held nothing else was made by the install
                //cut in place from the line on, since a file emptied first is lost to a full disk or a kill
                using var open = File.OpenWrite(file);
                open.Position = was.AsSpan().CommonPrefixLength(kept);
                open.Write(kept.AsSpan((int)open.Position));
                open.SetLength(kept.Length);
            }
            catch (Exception ex) { return $"couldn't take gatto's line out of {file}: {ex.Message}"; }
        return null;
    }

    private static bool IsLine(string line) => line.TrimEnd('\r') is PosixLine or FishLine;

    private static bool HasLine(string file)
    {
        try { return File.Exists(file) && Encoding.Latin1.GetString(File.ReadAllBytes(file)).Split('\n').Any(IsLine); }
        catch (Exception) { return false; }   //an unreadable file is not known to hold it
    }
}
