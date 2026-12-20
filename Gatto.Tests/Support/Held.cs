namespace Gatto.Tests.Support;

//a file nothing can replace or delete until this is disposed. an open handle does that on Windows, and on Linux only a folder with no write bit does, so there the whole folder is held
internal sealed class Held : IDisposable
{
    private readonly FileStream? _file;
    private readonly string _folder = "";

    internal Held(string path, FileShare share = FileShare.Read)
    {
        if (OperatingSystem.IsWindows()) _file = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        else File.SetUnixFileMode(_folder = Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        _file?.Dispose();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

//a superuser writes into any folder, so nothing is held from one outside Windows
public sealed class HeldFactAttribute : FactAttribute
{
    public HeldFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) Skip = "a superuser can delete a held file";
    }
}
