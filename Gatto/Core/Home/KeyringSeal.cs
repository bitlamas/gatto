using System.Diagnostics;
using System.Security.Cryptography;

namespace Gatto.Core.Home;

//the Linux seal: AES-GCM under one random key the desktop keyring holds (GNOME Keyring, KWallet, KeePassXC), reached through libsecret's own tool. no keyring, no secret
public sealed class KeyringSeal : ISecretSeal
{
    private const byte Version = 1;
    private const int KeyBytes = 32, NonceBytes = 12, TagBytes = 16, Head = 1 + NonceBytes + TagBytes;

    //a locked keyring asks for its password in a window, so the wait is long enough to type one
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    internal delegate (int Exit, string Out, string Err) Keyring(string[] args, string? input);

    //one key per user, kept for the life of the process so a read does not start a program each time
    private static readonly KeyringSeal Shared = new(RunTool, "extension-secrets");
    public static ISecretSeal ForThisUser() => Shared;

    private readonly Keyring _keyring;
    private readonly string _purpose;
    private readonly object _gate = new();
    private byte[]? _key;

    internal KeyringSeal(Keyring keyring, string purpose) => (_keyring, _purpose) = (keyring, purpose);

    public byte[] Seal(byte[] plain)
    {
        var key = Key(create: true)!;
        var output = new byte[Head + plain.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, output.AsSpan(Head), output.AsSpan(1 + NonceBytes, TagBytes));
        return output;
    }

    public byte[] Unseal(byte[] @sealed, string what)
    {
        if (@sealed.Length < Head || @sealed[0] != Version)
            throw new GattoConfigException($"cannot unseal {what}: gatto did not seal it on this system. Delete it and log in again");
        if (Key(create: false) is { } key)
        {
            if (TryOpen(key, @sealed) is { } plain) return plain;
            //the key may have been replaced since this process read it, so ask the keyring once more
            lock (_gate) _key = null;
            if (Key(create: false) is { } fresh)
                return TryOpen(fresh, @sealed) ?? throw new GattoConfigException($"cannot unseal {what}: the keyring no longer holds its key. Delete it and log in again");
        }
        //a keyring left locked answers as an empty one does, so the words must not send anyone to delete a secret that is still good
        throw new GattoConfigException($"cannot unseal {what}: the keyring gave no key for it. If the keyring is locked, unlock it and try again. If its key is gone, delete it and log in again");
    }

    private static byte[]? TryOpen(byte[] key, byte[] @sealed)
    {
        var plain = new byte[@sealed.Length - Head];
        using var aes = new AesGcm(key, TagBytes);
        try { aes.Decrypt(@sealed.AsSpan(1, NonceBytes), @sealed.AsSpan(Head), @sealed.AsSpan(1 + NonceBytes, TagBytes), plain); }
        catch (AuthenticationTagMismatchException) { return null; }
        return plain;
    }

    //null when the keyring gave none and none was asked to be made
    private byte[]? Key(bool create)
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            if (Lookup() is { } first) return _key = first;
            if (!create) return null;

            //two gattos that both found none must not each store one, the second would orphan what the first sealed. two terminals are two sessions, so the name spans them
            using var one = new Mutex(false, "gatto-keyring-" + _purpose, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            try { if (!one.WaitOne(Patience)) throw new GattoConfigException("another gatto is waiting for the keyring, try again"); }
            catch (AbandonedMutexException) { }   //its holder died, and the lookup below says what it left
            try
            {
                //a locked keyring whose window was closed also says it holds none, and a new key would replace the one in use. one that takes a write is open, so its next answer counts
                var check = _purpose + "-check";
                Store(check, "open");
                _keyring(["clear", .. Attributes(check)], null);
                if (Lookup() is { } held) return _key = held;
                var made = RandomNumberGenerator.GetBytes(KeyBytes);
                Store(_purpose, Convert.ToBase64String(made));
                //read back, so nothing is sealed under a key the keyring did not keep
                return _key = Lookup() is { } kept && kept.AsSpan().SequenceEqual(made) ? made : throw Refused("the key was not kept");
            }
            finally { one.ReleaseMutex(); }
        }
    }

    private static string[] Attributes(string purpose) => ["application", "gatto", "purpose", purpose];

    private void Store(string purpose, string text)
    {
        var (exit, _, err) = _keyring(["store", "--label=gatto extension secrets", .. Attributes(purpose)], text);
        if (exit != 0) throw Refused(err);
    }

    //the tool exits 1 in silence when there is no such item or the keyring stayed locked, and says why when the keyring did not answer
    private byte[]? Lookup()
    {
        var (exit, text, err) = _keyring(["lookup", .. Attributes(_purpose)], null);
        if (exit != 0) return err.Trim().Length == 0 ? null : throw Refused(err);
        var key = new byte[KeyBytes];
        return Convert.TryFromBase64String(text.Trim(), key, out var n) && n == KeyBytes ? key
            : throw Refused("the item gatto keeps there does not read as a key");
    }

    private static GattoConfigException Refused(string why) =>
        new($"gatto keeps secrets under a key in the system keyring, and the keyring did not answer: {why.Trim()}");

    //the key crosses on stdin and stdout and never as an argument, which any process could list
    private static (int, string, string) RunTool(string[] args, string? input)
    {
        if (PathTool.Find("secret-tool") is not { } tool)
            throw new GattoConfigException("gatto keeps secrets under a key in the system keyring, and needs the program secret-tool to reach it. Install libsecret, or libsecret-tools where your distribution splits it");
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (input is not null) p.StandardInput.Write(input);
            p.StandardInput.Close();
            if (!p.WaitForExit(Patience))
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }   //it ended by itself
                throw Refused("it is locked, or its window is still waiting for an answer");
            }
            //after the exit only a bounded grace, a half-read answer is a failure and never an empty keyring
            if (!Task.WaitAll([output, error], 2000)) throw Refused("its answer did not arrive whole");
            return (p.ExitCode, output.Result, error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { throw Refused(ex.Message); }
    }

    internal static Keyring SystemKeyring => RunTool;
}
