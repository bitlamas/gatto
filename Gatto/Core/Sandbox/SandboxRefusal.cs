using System.Text;

namespace Gatto.Core.Sandbox;

//the line a sandboxed result gains when its stderr shows a refused write, read from the stderr section alone
internal static class SandboxRefusal
{
    //type names and error ids, which a localised Windows keeps in English. no bare phrase alone, since a file read back can hold one
    private static readonly string[] WriteIds =
        ["UnauthorizedAccessException", "PermissionDenied", "MSB3191", "MSB3021", "PermissionError:[Errno13]", "EPERM"];

    //each is a refusal only beside the words that say a write was refused
    private static readonly string[] NativeIds = ["NativeCommandFailed"];
    private static readonly string[] AccessWords = ["Accessisdenied", "Accesstothepath"];

    //git and other POSIX tools say it in these words, with no id of their own
    private const string PosixWords = "Permissiondenied";

    //the hive's name arrives cut to HKEY_CURRENT_US... in the CategoryInfo line, so the prefix is what matches
    private static readonly string[] RegistryWords = ["HKEY_CURRENT_US", "HKCU:", "Registry::"];

    //a scratch state grants its own folder alone, so its line names neither the NuGet cache nor the grants
    public static string WriteLine(string project, bool scratch = false) => scratch
        ? $"sandbox: writes outside {project} are refused."
        : $"sandbox: writes outside {project}, the NuGet cache and sandbox_grants are refused.";

    public const string RegistryLine = "sandbox: writes to the registry are refused.";

    public const string SocketLine = "sandbox: the sockets of Docker, the desktop bus and other programs are out of reach.";

    public const string PrivilegeLine = "sandbox: sudo and other programs that raise privileges are refused.";

    public const string WindowsProgramLine = "sandbox: the shell cannot start Windows programs.";

    //the shell and the file tools see two folders under one name, and this names the one both can use
    public static string TmpLine(string temp) => $"sandbox: the shell has its own /tmp, which the file tools find at {temp}.";

    //what a Linux result gains: the kernel names a refused write in one way, and a hidden service is named by the program that missed it
    public static string? LinuxNote(string stderr, string project, string? temp = null)
    {
        var flat = Flatten(stderr);
        bool Says(string words) => flat.Contains(words, StringComparison.OrdinalIgnoreCase);
        if (Says("Read-onlyfilesystem") || flat.Contains("EROFS", StringComparison.Ordinal)) return LinuxWriteLine(project);
        if (Says("docker.sock") || Says("podman.sock") || Says("Failedtoconnectto") && Says("bus")) return SocketLine;
        if (Says("nonewprivileges")) return PrivilegeLine;
        if (flat.Contains("WSL(", StringComparison.Ordinal) && flat.Contains("ERROR:Util", StringComparison.Ordinal)) return WindowsProgramLine;
        return temp is not null && Says("Nosuchfileordirectory") && (Says("'/tmp/") || Says(":/tmp/") || Says("/var/tmp/")) ? TmpLine(temp) : null;
    }

    //what a file tool adds when it finds nothing under the name the shell uses for its own folder
    public static string TmpNote(SandboxState? sandbox, string path)
    {
        if (!OperatingSystem.IsLinux() || sandbox is not { On: true, Temp: { } temp }) return "";
        var shared = path.StartsWith("/tmp/", StringComparison.Ordinal) || path.StartsWith("/var/tmp/", StringComparison.Ordinal);
        return shared && !path.StartsWith(temp, StringComparison.Ordinal) ? Environment.NewLine + TmpLine(temp) : "";
    }

    public static string LinuxWriteLine(string project) =>
        $"sandbox: writes outside {project}, /tmp, the NuGet cache and sandbox_grants are refused.";

    //a server left running with & is gone before the next command, and the model would look for it
    public const string EndedLine = "sandbox: what a command leaves running ends with it; run a server with background true.";

    internal static bool LeavesRunning(string command) =>
        Background.IsMatch(Quoted.Replace(HereText.Replace(command, "\n"), "''"));

    //text a command carries and does not run: a file written through a here-document, then whatever is quoted, escaped or a comment
    private static readonly System.Text.RegularExpressions.Regex HereText = new(@"<<-?\s*(['""]?)(\w+)\1[^\n]*\n.*?^\s*\2\s*$",
        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Quoted = new(@"'[^']*'|""(?:\\.|[^""\\])*""|\\.|(?<=^|\s)#[^\n]*",
        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Background = new(@"(?<![&>|<])&(?![&>])|(?:^|[;|&(\n])\s*setsid\s+(?:-f|--fork)\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    //null when nothing matched, one line otherwise, the registry's when the refusal names a key. whitespace goes before matching, since a long id wraps at the console's width
    public static string? Note(string stderr, string project, IReadOnlyList<string>? roots = null, bool scratch = false)
    {
        var flat = Flatten(stderr);
        var refused = WriteIds.Any(id => flat.Contains(id, StringComparison.Ordinal))
            || (NativeIds.Any(id => flat.Contains(id, StringComparison.Ordinal)) && AccessWords.Any(w => flat.Contains(w, StringComparison.Ordinal)))
            || flat.Contains(PosixWords, StringComparison.Ordinal);
        if (!refused) return null;
        if (RegistryWords.Any(w => flat.Contains(w, StringComparison.OrdinalIgnoreCase))) return RegistryLine;
        //a refused path inside the labelled folders is not the sandbox's refusal but a file the user labelled or another process holds
        var paths = RefusedPaths(stderr);
        IReadOnlyList<string> inside = roots is { Count: > 0 } ? roots : [project];
        return paths.Count > 0 && paths.All(p => inside.Any(r => Under(p, r))) ? null : WriteLine(project, scratch);
    }

    //the paths the refusal names, in the forms .NET, MSBuild, python and the POSIX tools write them. lines are joined since PowerShell wraps at the console's width
    internal static IReadOnlyList<string> RefusedPaths(string stderr)
    {
        var text = stderr.Replace("\r", "").Replace("\n", "");
        var found = new List<string>();
        Collect(text, "Access to the path", '\'', '\'', found);
        Collect(text, "Unable to create directory", '"', '"', found);
        Collect(text, "\" to", '"', '"', found);
        Collect(text, "Permission denied:", '\'', '\'', found);
        for (var at = text.IndexOf("': Permission denied", StringComparison.Ordinal); at > 0;
             at = text.IndexOf("': Permission denied", at + 1, StringComparison.Ordinal))
            if (text.LastIndexOf('\'', at - 1) is var open and >= 0) Keep(text[(open + 1)..at], found);
        return found;
    }

    //the text between the quotes that follow the marker, spaces allowed before the opening one
    private static void Collect(string text, string marker, char open, char close, List<string> found)
    {
        for (var at = text.IndexOf(marker, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + 1, StringComparison.Ordinal))
        {
            var i = at + marker.Length;
            while (i < text.Length && text[i] == ' ') i++;
            if (i >= text.Length || text[i] != open) continue;
            var end = text.IndexOf(close, i + 1);
            if (end > i) Keep(text[(i + 1)..end], found);
        }
    }

    //only a full path can be placed inside or outside a folder, so a relative one counts as no path
    private static void Keep(string candidate, List<string> found)
    {
        try { if (Path.IsPathFullyQualified(candidate)) found.Add(Path.GetFullPath(candidate)); }
        catch (ArgumentException) { }
    }

    private static bool Under(string path, string root)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return path.Equals(r, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Flatten(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) if (!char.IsWhiteSpace(c)) sb.Append(c);
        return sb.ToString();
    }
}
