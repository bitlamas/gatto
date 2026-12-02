namespace Gatto.Core.Home;

//one writer at a time across processes: a file opened without sharing and deleted when its handle closes, so a killed holder leaves no lock behind
public static class HomeLock
{
    private const int BoundMs = 2000;
    private const int StepMs = 50;

    //a held lock and a lock in its release window both throw on open, as access denied or as a sharing violation, so both are retried
    public static IDisposable Acquire(string path)
    {
        var deadline = Environment.TickCount64 + BoundMs;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                    bufferSize: 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not DirectoryNotFoundException)
            {
                if (Environment.TickCount64 >= deadline) throw;
                Thread.Sleep(StepMs);
            }
        }
    }
}
