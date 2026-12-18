namespace Gatto.Extensions;

//what the launch learned of each source discovery found: its name in discovery order, off at launch, or the first line of why it did not load
public sealed class ExtensionLedger
{
    private readonly List<string> _names = new();
    private readonly HashSet<string> _off = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unaccepted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Names => _names;

    //the content hash vetting reads, kept for the first entry of a name so a file and a folder of one name keep the file's
    public void Seen(string name, string? contentHash = null)
    {
        if (!_names.Contains(name, StringComparer.Ordinal)) _names.Add(name);
        if (contentHash is not null) _hashes.TryAdd(name, contentHash);
    }

    public string? HashOf(string name) => _hashes.GetValueOrDefault(name);

    public void Off(string name) => _off.Add(name);

    public bool IsOff(string name) => _off.Contains(name);

    //a source the launch did not run for want of the user's yes
    public void Unaccepted(string name) => _unaccepted.Add(name);

    public bool IsUnaccepted(string name) => _unaccepted.Contains(name);

    //the first failure is the one the row shows, a later one is the same file's fallout
    public void Failed(string name, string line) => _errors.TryAdd(name, line.Split('\n')[0].TrimEnd('\r'));

    public string? ErrorOf(string name) => _errors.GetValueOrDefault(name);
}
