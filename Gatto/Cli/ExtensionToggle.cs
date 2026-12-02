using Gatto.Core.Home;
using Gatto.Core.Tools;
using Gatto.Terminal;

namespace Gatto.Cli;

//turns one source on or off: the session's flag first when there is a session, then the one name in gatto.json, a failed write coming back as its line
public static class ExtensionToggle
{
    //a null armed set is the CLI, which has no launch and writes the file alone
    public static string? Set(ArmedSources? armed, string home, string name, bool on)
    {
        armed?.Set(name, on);
        try { GattoConfigWriter.SetExtensionOff(home, name, off: !on); return null; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return TermText.Sanitize(ex.Message); }
    }
}
