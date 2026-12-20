using System.Text;

namespace Gatto.Core.Home;

//files and folders no other user reads, for what may hold a key or a conversation. on Windows the profile's own permissions already say so
internal static class OwnerOnly
{
    internal const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    //an existing folder keeps the mode its owner gave it
    internal static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, FileMode | UnixFileMode.UserExecute);
    }

    //the mode is set before the text goes in, on a new file and on one that stands
    internal static void WriteText(string path, string text, UnixFileMode mode = FileMode)
    {
        if (!OperatingSystem.IsWindows())
        {
            using (new FileStream(path, new FileStreamOptions { Mode = System.IO.FileMode.OpenOrCreate, Access = FileAccess.Write, UnixCreateMode = FileMode })) { }
            File.SetUnixFileMode(path, mode);
        }
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
}
