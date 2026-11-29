namespace Gatto.Core.Home;

//another caller's read or write holds a home file for milliseconds, so a step that meets it is tried again before it fails
internal static class FileRetry
{
    public static T Retried<T>(Func<T> step)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return step(); }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(10); }
        }
    }

    public static void Retried(Action step) => Retried(() => { step(); return true; });
}
