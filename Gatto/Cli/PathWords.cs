namespace Gatto.Cli;

//how a screen spells a path, display only. nothing written to disk goes through here
internal static class PathWords
{
    //a path under the user's folder as ~ and the rest, the way a shell spells it. anything outside it, or the folder's own letters run on (you2), prints whole
    public static string Home(string path, string profile) => Gatto.Core.Home.GattoHome.UnderProfile(path, profile);

    //the shorter of the cwd-relative path and the ~ one, so a row naming a folder stays on one line
    public static string Short(string path, string cwd)
    {
        var best = Home(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var rel = Path.GetRelativePath(cwd, path);
        return rel.Length < best.Length ? rel : best;
    }

    //the ~ spelling for every path in a sentence, where the user's folder starts a word. a longer path that only holds its letters stays whole
    public static string InText(string text, string profile)
    {
        var root = profile.TrimEnd('\\', '/');
        return root.Length == 0 ? text : System.Text.RegularExpressions.Regex.Replace(text,
            $@"(?<![^\s'""(\[]){System.Text.RegularExpressions.Regex.Escape(root)}(?=[\\/])", "~",
            Gatto.Core.PathCase.Comparison is StringComparison.OrdinalIgnoreCase ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : System.Text.RegularExpressions.RegexOptions.None);
    }

    //the short form for a launch, and the ~ one when the launch moved to a session's own folder, where a relative path would be read against the shell's
    public static string Of(string path, string cwd, string startedIn) =>
        string.Equals(cwd, startedIn, Gatto.Core.PathCase.Comparison) ? Short(path, cwd) : Home(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
}
