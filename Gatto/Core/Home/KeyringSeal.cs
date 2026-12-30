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

    public const string LockedLine = "your keyring is locked. Unlock the keyring and start gatto again";
    public const string NoneLine = "this machine has no keyring and gatto keeps your secrets there. Install GNOME Keyring or KWallet, then log in";
    public const string NoScreenLine = "KDE's keyring cannot open without a desktop. Run gatto once from the desktop and unlock it there";

    //set while a person watches the wait and can leave it, so the keyring's own window may take as long as they need. null keeps the fixed patience
    internal static readonly AsyncLocal<CancellationToken?> Until = new();

    internal delegate (int Exit, string Out, string Err) Keyring(string[] args, string? input);

    //one key per user, kept for the life of the process so a read does not start a program each time
    private static readonly KeyringSeal Shared = new(RunTool, "extension-secrets", () => KeyringService.Open(Run));
    public static ISecretSeal ForThisUser() => Shared;

    private readonly Keyring _keyring;
    private readonly string _purpose;
    private readonly Func<KeyringService.State>? _open;
    private readonly object _gate = new();
    private byte[]? _key;

    internal KeyringSeal(Keyring keyring, string purpose, Func<KeyringService.State>? open = null) => (_keyring, _purpose, _open) = (keyring, purpose, open);

    //finding or making the key is the whole proof: the keyring answered, took a write and gave it back
    public void Ready() => Key(create: true);

    public bool AsksAPerson => true;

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
                return TryOpen(fresh, @sealed) ?? throw new SecretLostException($"cannot unseal {what}: the keyring no longer holds its key. Log in again");
        }
        //a keyring left locked answers as an empty one does. one that takes a write is open, so only then is the key gone
        lock (_gate)
        {
            ProveOpen();
            if (Lookup() is { } late && TryOpen(_key = late, @sealed) is { } opened) return opened;
        }
        throw new SecretLostException($"cannot unseal {what}: the keyring no longer holds its key. Log in again");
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
            try { if (!one.WaitOne(Patience)) throw new KeyringException("another gatto is waiting for the keyring, try again"); }
            catch (AbandonedMutexException) { }   //its holder died, and the lookup below says what it left
            try
            {
                //a locked keyring whose window was closed also says it holds none, and a new key would replace the one in use. one that takes a write is open, so its next answer counts
                ProveOpen();
                if (Lookup() is { } held) return _key = held;
                var made = RandomNumberGenerator.GetBytes(KeyBytes);
                Store(_purpose, Convert.ToBase64String(made));
                //read back, so nothing is sealed under a key the keyring did not keep
                return _key = Lookup() is { } kept && kept.AsSpan().SequenceEqual(made) ? made : throw Refused("the key was not kept");
            }
            finally { one.ReleaseMutex(); }
        }
    }

    internal static bool HoldsUserKey() => Shared.Holds();
    internal static string? RemoveUserKey() => Shared.Forget();

    //whether the keyring has the entry. a search finds it in a locked keyring too, and GNOME's opens no password window for one. its answer can hold the key, so nothing but its length is read
    internal bool Holds()
    {
        try { return Found(); }
        catch (KeyringException) { return false; }
    }

    //a search that fails with an error has not said the entry is gone, so it throws
    private bool Found()
    {
        var (exit, found, err) = Asked("search");
        if (found.Trim().Length > 0) return true;
        return exit != 0 && err.Trim().Length > 0 ? throw new KeyringException(SaysLocked(err) ? StaysLocked : err.Trim()) : false;
    }

    //one question about the entry, asked again when gatto had to start KDE's keyring for it
    private (int Exit, string Out, string Err) Asked(string verb)
    {
        var answer = _keyring([verb, .. Attributes(_purpose)], null);
        if (answer.Exit == 0 || answer.Err.Trim().Length == 0 || SaysLocked(answer.Err)) return answer;
        return _open?.Invoke() switch
        {
            KeyringService.State.Started => _keyring([verb, .. Attributes(_purpose)], null),
            KeyringService.State.NoScreen => throw new KeyringException("KDE's keyring cannot open without a desktop"),
            _ => answer,
        };
    }

    //takes the key out of the keyring, null when it is gone or what kept it there. the tool is silent about a keyring left locked, so the entry is looked for again
    internal string? Forget()
    {
        lock (_gate) _key = null;
        try
        {
            var (exit, _, err) = Asked("clear");
            if (exit == 0) return null;
            if (err.Trim().Length > 0) return SaysLocked(err) ? StaysLocked : err.Trim();
            return Found() ? StaysLocked : null;
        }
        //the line for a session tells the user to start gatto again, and here gatto is leaving
        catch (KeyringException ex) { return ex.Message == LockedLine ? StaysLocked : ex.Message; }
    }

    private void ProveOpen()
    {
        var check = _purpose + "-check";
        Store(check, "open");
        _keyring(["clear", .. Attributes(check)], null);
    }

    internal const string StaysLocked = "the keyring is locked";

    //the name the user sees in the keyring's own program
    internal const string Label = "gatto extension secrets";

    private static string[] Attributes(string purpose) => ["application", "gatto", "purpose", purpose];

    private void Store(string purpose, string text)
    {
        var (exit, _, err) = _keyring(["store", "--label=" + Label, .. Attributes(purpose)], text);
        if (exit != 0) throw SaysLocked(err) ? new KeyringException(LockedLine) : Refused(err);
    }

    //what the tool says when the unlock window was closed: GNOME's refusal names the lock, and KDE's answers with no item at all
    private static bool SaysLocked(string err) =>
        err.Contains("locked", StringComparison.OrdinalIgnoreCase) || err.Contains("Can't find item at path", StringComparison.Ordinal);

    //the tool exits 1 in silence when there is no such item or the keyring stayed locked, and says why when the keyring did not answer
    private byte[]? Lookup()
    {
        var (exit, text, err) = _keyring(["lookup", .. Attributes(_purpose)], null);
        if (exit != 0 && err.Trim().Length > 0 && !SaysLocked(err))
            //KDE's ring answers under the common name only once it runs, so gatto starts it and asks again
            switch (_open?.Invoke())
            {
                case KeyringService.State.Started: (exit, text, err) = _keyring(["lookup", .. Attributes(_purpose)], null); break;
                case KeyringService.State.None: throw new KeyringException(NoneLine);
                case KeyringService.State.NoScreen: throw new KeyringException(NoScreenLine);
            }
        if (exit != 0 && err.Trim().Length > 0) throw SaysLocked(err) ? new KeyringException(LockedLine) : Refused(err);
        if (exit != 0) return null;
        if (text.Trim().Length == 0) return null;   //KDE keeps an item with no value when the machine stops before it writes the wallet
        var key = new byte[KeyBytes];
        return Convert.TryFromBase64String(text.Trim(), key, out var n) && n == KeyBytes ? key
            : throw Refused("the item gatto keeps there does not read as a key");
    }

    private static KeyringException Refused(string why) =>
        new($"gatto keeps secrets under a key in the system keyring, and the keyring did not answer: {why.Trim()}");

    //the key crosses on stdin and stdout and never as an argument, which any process could list
    private static (int, string, string) RunTool(string[] args, string? input)
    {
        if (PathTool.Find("secret-tool") is not { } tool)
            throw new KeyringException("gatto keeps secrets under a key in the system keyring, and needs the program secret-tool to reach it. Install libsecret, or libsecret-tools where your distribution splits it");
        return Run(tool, args, input, Patience) ?? throw new KeyringException(LockedLine);
    }

    //null when the program gave no answer in the time it had
    private static (int, string, string)? Run(string tool, string[] args, string? input, TimeSpan patience)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        var until = Until.Value;
        try
        {
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (input is not null) p.StandardInput.Write(input);
            p.StandardInput.Close();
            var from = Stopwatch.GetTimestamp();
            while (!p.WaitForExit(100))
            {
                if (until is { IsCancellationRequested: false } || until is null && Stopwatch.GetElapsedTime(from) < patience) continue;
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }   //it ended by itself
                until?.ThrowIfCancellationRequested();
                return null;
            }
            //after the exit only a bounded grace, a half-read answer is a failure and never an empty keyring
            if (!Task.WaitAll([output, error], 2000)) throw Refused("its answer did not arrive whole");
            return (p.ExitCode, output.Result, error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { throw Refused(ex.Message); }
    }

    internal static Keyring SystemKeyring => RunTool;
}
