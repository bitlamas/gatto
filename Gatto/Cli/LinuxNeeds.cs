using System.Runtime.InteropServices;

namespace Gatto.Cli;

//the one library .NET takes from the system. without it the runtime aborts at the first connection, so gatto says it first
internal static class LinuxNeeds
{
    //the versions .NET looks for, and a distribution may ship a newer one only
    private static readonly string[] OpenSsl = ["libssl.so.3", "libssl.so.1.1"];

    //the exit code of a run that cannot work here, its reason said, or null to go on
    internal static int? Refusal(string[] argv)
    {
        if (!Connects(argv) || Missing() is not { } missing) return null;
        Console.Error.WriteLine(missing);
        return 1;
    }

    private static string? Missing() =>
        !OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("DOTNET_OPENSSL_VERSION_OVERRIDE") is { Length: > 0 } ? null
            : Missing(name => NativeLibrary.TryLoad(name, out _));

    internal static string? Missing(Func<string, bool> loads) =>
        OpenSsl.Any(loads) ? null
            : "gatto needs OpenSSL 3 and this system doesn't have it. Install it with your package manager: "
              + "the package is libssl3 on Debian and Ubuntu, openssl3-libs on recent Fedora, libopenssl3 on openSUSE, openssl on most others.";

    //these connect to nothing, so they answer on any system
    internal static bool Connects(string[] argv) =>
        !(argv is [var word, ..] && (word is "--version" or "-v" or "version" or "--help" or "-h" or "help" || word == Gatto.Core.Hardware.HardwareProbe.ChildWord));
}
