namespace Gatto.Roles.Audition.Work;

//the list of runs, the newest first and never by how one went. it is the one page with several models on it, and it holds no count of done turns
internal static class IndexPage
{
    internal const string FileName = "index.html";

    //every folder of a run under root, with no record where gatto can't read one
    public static IReadOnlyList<(string Folder, RunRecord? Run)> Runs(string root) =>
        [.. new DirectoryInfo(root).EnumerateDirectories().Select(d => (d.Name, RunRecord.Read(d.FullName)))];

    public static string Html(IReadOnlyList<(string Folder, RunRecord? Run)> runs)
    {
        var read = runs.Where(r => r.Run is not null).OrderByDescending(r => r.Run!.Started).ThenByDescending(r => r.Folder, StringComparer.Ordinal);
        string[] unread = [.. runs.Where(r => r.Run is null).Select(r => r.Folder).Order(StringComparer.Ordinal)];
        return PageParts.Page("work auditions", $"""
            <h1>Work auditions</h1>
            <div class="facts"><span>The newest run first</span></div>
            <div class="box">{PageParts.Cat("hat", Sprites.PerchHat)}<table><thead><tr><th>Started</th><th>Model</th><th>Set</th><th>Thinking</th><th>Context</th><th></th></tr></thead><tbody>
            {string.Join('\n', read.Select(r => Row(r.Folder, r.Run!)))}
            </tbody></table></div>
            {(unread.Length == 0 ? "" : $"<h2>Not read</h2>\n<ul>{string.Join('\n', unread.Select(f => $"<li>{PageParts.Safe(f)}</li>"))}</ul>")}
            """);
    }

    private static string Row(string folder, RunRecord run) =>
        $"""<tr><td>{ReportPage.Date(run.Started)}</td><td><a href="{PageParts.Safe($"{Uri.EscapeDataString(folder)}/{ReportPage.FileName}")}">{PageParts.Safe(run.Model)}</a></td><td>{run.Set}</td><td>{PageParts.Safe(run.Stamp.ThinkingNote)}</td><td>{WorkWords.Number(run.Stamp.Context)}</td><td>{Word(run.End)}</td></tr>""";

    //a run that completed has no word
    private static string Word(RunEnd end) => end switch
    {
        RunEnd.Stopped => "stopped",
        RunEnd.ServerDied => "the server stopped",
        _ => "",
    };
}
