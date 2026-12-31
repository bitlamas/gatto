using Gatto.Core.Home;

namespace Gatto.Tests.Support;

//a folder's own settings file, written as a user writes it
internal static class ProjectFile
{
    //the file as a line names it to someone in its folder
    public static readonly string Shown = Path.Combine(".gatto", ProjectSettings.FileName);

    public static string At(string folder) => Path.Combine(folder, ".gatto", ProjectSettings.FileName);

    public static string Set(string folder, string settings) => Write(folder, $$"""{"format":1,"settings":{{settings}}}""");

    public static string Write(string folder, string content)
    {
        var path = At(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
