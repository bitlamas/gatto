namespace Gatto.Core.Repos;

//whether a DLL under .cache is a source's, exact on the shape the host writes: name, dash, 12 lower-case hex, .dll, so a never claims the DLL of a-b
public static class CacheName
{
    private const int HashLength = 12;

    public static bool IsOf(string fileName, string name)
    {
        if (fileName.Length != name.Length + 1 + HashLength + 4) return false;
        if (!fileName.StartsWith(name, StringComparison.OrdinalIgnoreCase) || fileName[name.Length] != '-') return false;
        if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = name.Length + 1; i < name.Length + 1 + HashLength; i++)
            if (fileName[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
