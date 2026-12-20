using System.Diagnostics;

namespace Gatto.Core;

//a child in a session of its own has no terminal. it cannot ask a question nobody sees, take the keys typed to gatto, or be hung up with the window
internal static class OwnSession
{
    //setsid becomes the program, so the pid is the program's. false when this is Linux and the machine has no setsid
    internal static bool Wrap(ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsLinux()) return true;
        if (PathTool.Find("setsid") is not { } setsid) return false;
        psi.ArgumentList.Insert(0, psi.FileName);
        psi.FileName = setsid;
        return true;
    }
}
