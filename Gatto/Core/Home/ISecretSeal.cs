namespace Gatto.Core.Home;

//seals the bytes of an extension's secrets for this user. what names the file in a failure, since the seal never sees a path
public interface ISecretSeal
{
    byte[] Seal(byte[] plain);
    byte[] Unseal(byte[] @sealed, string what);

    //proves a secret can be kept before a login asks anyone for a code, and throws where it can't. a seal that nothing has to open is always ready
    void Ready() { }

    //whether opening it can wait for a person, as a keyring's password window does
    bool AsksAPerson => false;
}

//the keyring did not open, so a secret sealed before may still be good and no new login is asked for
public sealed class KeyringException(string message) : GattoConfigException(message);

//the key a secret was sealed under is gone, so only a new login replaces it
public sealed class SecretLostException(string message) : GattoConfigException(message);

//the seal this OS offers, and no plaintext fallback where it offers none
public static class SecretSeal
{
    public static ISecretSeal ForThisOs() =>
        OperatingSystem.IsWindows() ? new DpapiSeal()
        : OperatingSystem.IsLinux() ? KeyringSeal.ForThisUser()
        : new UnsupportedSeal();
}

//an OS with neither a data protection API nor a keyring gatto can reach keeps no secret at all, rather than one in the clear
public sealed class UnsupportedSeal : ISecretSeal
{
    private const string Message = "secrets need the Windows data protection API or a Linux keyring; this OS has no seal";

    public byte[] Seal(byte[] plain) => throw new GattoConfigException(Message);
    public byte[] Unseal(byte[] @sealed, string what) => throw new GattoConfigException(Message);
    public void Ready() => throw new GattoConfigException(Message);
}
