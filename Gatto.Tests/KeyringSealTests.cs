using Gatto.Core;
using Gatto.Core.Home;

namespace Gatto.Tests;

public sealed class KeyringSealTests
{
    //a keyring in memory, answering as secret-tool does
    private sealed class Ring
    {
        public string? Held;
        public string Error = "";
        //a locked keyring asks for its password at each call. a lookup whose window is closed is silent, and a store says so
        public bool Locked, OpensForAStore;
        public List<string> Calls { get; } = [];
        public int KeysStored { get; private set; }

        public (int, string, string) Answer(string[] args, string? input)
        {
            Calls.Add(string.Join(' ', args));
            if (Error.Length > 0) return (1, "", Error);
            //a search answers for a locked keyring too, without the secret, and exits 0 when it finds nothing
            if (args[0] == "search") return Held is null ? (0, "", "") : (0, "[/1]\nlabel = x\n", Locked ? "secret-tool: Cannot get secret of a locked object" : "");
            if (args[0] == "store" && OpensForAStore) Locked = false;
            if (Locked) return (1, "", args[0] == "store" ? "secret-tool: Cannot create an item in a locked collection" : "");
            if (args[^1].EndsWith("-check", StringComparison.Ordinal)) return (0, "", "");
            if (args[0] == "store") { Held = input; KeysStored++; return (0, "", ""); }
            if (args[0] == "clear") { var had = Held is not null; Held = null; return (had ? 0 : 1, "", ""); }
            return Held is null ? (1, "", "") : (0, Held, "");
        }
    }

    private static KeyringSeal New(Ring ring) => new(ring.Answer, "test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void WHAT_ONE_GATTO_SEALS_ANOTHER_OPENS()
    {
        var ring = new Ring();
        var sealedBytes = New(ring).Seal("the token"u8.ToArray());

        Assert.Equal("the token"u8.ToArray(), New(ring).Unseal(sealedBytes, "x.bin"));
        Assert.DoesNotContain("the token", System.Text.Encoding.Latin1.GetString(sealedBytes), StringComparison.Ordinal);
        Assert.Equal(1, ring.KeysStored);
        Assert.Single(ring.Calls, c => c.StartsWith("clear", StringComparison.Ordinal) && c.EndsWith("-check", StringComparison.Ordinal));
        Assert.DoesNotContain(ring.Calls, c => c.Contains(ring.Held!, StringComparison.Ordinal));   //an argument is readable by any process
    }

    [Fact]
    public void TWO_SEALS_OF_ONE_TEXT_DIFFER_AND_A_CHANGED_BYTE_IS_REFUSED()
    {
        var seal = New(new Ring());
        var one = seal.Seal([1, 2, 3]);
        Assert.NotEqual(one, seal.Seal([1, 2, 3]));
        one[^1] ^= 1;
        Assert.Contains("x.bin", Assert.Throws<SecretLostException>(() => seal.Unseal(one, "x.bin")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_KEY_IS_FOUND_AND_FORGOTTEN()
    {
        var ring = new Ring();
        var seal = New(ring);
        Assert.False(seal.Holds());
        Assert.Null(seal.Forget());

        var sealedBytes = seal.Seal([1]);
        Assert.True(seal.Holds());
        Assert.Null(seal.Forget());
        Assert.Null(ring.Held);
        Assert.Throws<SecretLostException>(() => seal.Unseal(sealedBytes, "x.bin"));   //the copy this process held went too
    }

    //the tool clears nothing in a locked keyring and says nothing about it
    [Fact]
    public void A_KEY_LEFT_IN_A_LOCKED_KEYRING_IS_SAID()
    {
        var ring = new Ring();
        var seal = New(ring);
        seal.Seal([1]);
        ring.Locked = true;
        Assert.True(seal.Holds());
        Assert.Equal("the keyring is locked", seal.Forget());
        Assert.NotNull(ring.Held);

        //the window left open until gatto gives up throws the line of a session, which has no place in an uninstall
        Assert.Equal("the keyring is locked", new KeyringSeal((_, _) => throw new KeyringException(KeyringSeal.LockedLine), "test-y").Forget());
    }

    //a doubt after the clear is never told as a key that went
    [Theory]
    [InlineData("secret-tool: Can't find item at path /org/freedesktop/secrets/collection/x/1", false)]
    [InlineData("", true)]
    [InlineData("", false)]
    public void A_KEYRING_THAT_NAMES_ITS_LOCK_OR_STOPS_ANSWERING_KEPT_THE_KEY(string clearSays, bool searchHangs)
    {
        var seal = new KeyringSeal((args, _) => args[0] == "clear" ? (1, "", clearSays)
            : searchHangs ? throw new KeyringException(KeyringSeal.LockedLine) : (1, "", "secret-tool: Cannot get secret of a locked object"), "test-z");
        Assert.Equal("the keyring is locked", seal.Forget());
    }

    [Fact]
    public void A_SEARCH_THAT_FAILS_AFTER_A_SILENT_CLEAR_SAYS_ITS_ERROR_AND_FINDS_NO_KEY()
    {
        var seal = new KeyringSeal((args, _) => (1, "", args[0] == "search" ? "secret-tool: Connection refused\n" : ""), "test-w");
        Assert.Equal("secret-tool: Connection refused", seal.Forget());
        Assert.False(seal.Holds());
    }

    [Fact]
    public void A_KEYRING_GATTO_HAS_TO_START_IS_ASKED_AGAIN()
    {
        var ring = new Ring { Error = "secret-tool: no service" };
        Assert.True(new KeyringSeal(ring.Answer, "test-x", () => { ring.Error = ""; ring.Held = "k"; return KeyringService.State.Started; }).Holds());

        var noScreen = new KeyringSeal(new Ring { Error = "secret-tool: no service" }.Answer, "test-x", () => KeyringService.State.NoScreen);
        Assert.False(noScreen.Holds());
        Assert.Equal("KDE's keyring cannot open without a desktop", noScreen.Forget());
    }

    [Fact]
    public void A_KEYRING_THAT_DOES_NOT_ANSWER_NAMES_NO_KEY_AND_SAYS_WHY_IT_FORGOT_NONE()
    {
        var ring = new Ring { Error = "secret-tool: no service" };
        Assert.False(New(ring).Holds());
        Assert.Equal("secret-tool: no service", New(ring).Forget());

        var started = new KeyringSeal(ring.Answer, "test-x", () => { ring.Error = ""; ring.Held = "k"; return KeyringService.State.Started; });
        Assert.Null(started.Forget());
        Assert.Null(ring.Held);
    }

    [Fact]
    public void A_LOST_KEY_IS_SAID_AND_NO_NEW_ONE_IS_MADE_BY_A_READ()
    {
        var ring = new Ring();
        var sealedBytes = New(ring).Seal([1]);
        ring.Held = null;

        Assert.Contains("Log in again", Assert.Throws<SecretLostException>(() => New(ring).Unseal(sealedBytes, "x.bin")).Message, StringComparison.Ordinal);
        Assert.Null(ring.Held);
    }

    [Fact]
    public void A_KEY_REPLACED_WHILE_GATTO_RUNS_IS_READ_AGAIN()
    {
        var ring = new Ring();
        var running = New(ring);
        running.Seal([1]);
        ring.Held = null;
        var later = New(ring).Seal([2]);

        Assert.Equal([2], running.Unseal(later, "x.bin"));
    }

    //the lookup's window was closed and the next one was answered. a second key would leave every secret sealed before it unreadable
    [Fact]
    public void A_KEYRING_UNLOCKED_ONLY_FOR_THE_STORE_KEEPS_THE_KEY_IT_HELD()
    {
        var ring = new Ring();
        var before = New(ring).Seal([1]);
        (ring.Locked, ring.OpensForAStore) = (true, true);
        var after = New(ring).Seal([2]);

        Assert.Equal(1, ring.KeysStored);
        Assert.Equal([1], New(ring).Unseal(before, "x.bin"));
        Assert.Equal([2], New(ring).Unseal(after, "x.bin"));
    }

    [Fact]
    public void A_KEYRING_THAT_STAYS_LOCKED_SEALS_NOTHING_AND_IS_NOT_CALLED_EMPTY()
    {
        var ring = new Ring();
        var sealedBytes = New(ring).Seal([1]);
        ring.Locked = true;

        Assert.Equal(KeyringSeal.LockedLine, Assert.Throws<KeyringException>(() => New(ring).Seal([2])).Message);
        Assert.Equal(KeyringSeal.LockedLine, Assert.Throws<KeyringException>(() => New(ring).Unseal(sealedBytes, "x.bin")).Message);
        Assert.Equal(KeyringSeal.LockedLine, Assert.Throws<KeyringException>(() => New(ring).Ready()).Message);
        Assert.Equal(1, ring.KeysStored);
    }

    //a keyring that fails is not an empty one, or a new key would be stored over the one in use
    [Fact]
    public void A_KEYRING_THAT_DOES_NOT_ANSWER_IS_NEVER_READ_AS_EMPTY()
    {
        var ring = new Ring { Error = "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY" };
        Assert.Contains("autolaunch", Assert.Throws<KeyringException>(() => New(ring).Seal([1])).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ring.Calls, c => c.StartsWith("store", StringComparison.Ordinal));
    }

    //a machine that stopped right after the first login keeps the item with no value, and every later login failed on it
    [Fact]
    public void AN_ITEM_LEFT_EMPTY_IS_NO_KEY_AND_THE_NEXT_LOGIN_REPLACES_WHAT_IT_SEALED()
    {
        var home = Directory.CreateTempSubdirectory("gatto-ring-").FullName;
        try
        {
            var ring = new Ring();
            new ExtensionSecrets(home, "hosted", New(ring)).Set("refresh", "old");
            ring.Held = "";
            var later = new ExtensionSecrets(home, "hosted", New(ring));

            Assert.Throws<SecretLostException>(() => later.Get("refresh"));
            later.Set("refresh", "new");
            Assert.Equal("new", new ExtensionSecrets(home, "hosted", New(ring)).Get("refresh"));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    //a locked keyring is not a lost key, so a login that could not read the old secret never writes over it
    [Fact]
    public void A_LOCKED_KEYRING_NEVER_LETS_A_SECRET_BE_REPLACED()
    {
        var home = Directory.CreateTempSubdirectory("gatto-ring-").FullName;
        try
        {
            var ring = new Ring();
            new ExtensionSecrets(home, "hosted", New(ring)).Set("refresh", "old");
            ring.Locked = true;
            Assert.Throws<KeyringException>(() => new ExtensionSecrets(home, "hosted", New(ring)).Set("refresh", "new"));
            ring.Locked = false;
            Assert.Equal("old", new ExtensionSecrets(home, "hosted", New(ring)).Get("refresh"));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    //what each keyring says when its window is closed
    [Theory]
    [InlineData("secret-tool: Cannot create an item in a locked collection")]
    [InlineData("secret-tool: Can't find item at path /org/freedesktop/secrets/collection/x/1")]
    public void A_CLOSED_WINDOW_IS_A_LOCKED_KEYRING(string said) =>
        Assert.Equal(KeyringSeal.LockedLine, Assert.Throws<KeyringException>(() => new KeyringSeal(new Ring { Error = said }.Answer, "t", () => KeyringService.State.Answers).Ready()).Message);

    [Theory]
    [InlineData(KeyringService.State.None, KeyringSeal.NoneLine)]
    [InlineData(KeyringService.State.NoScreen, KeyringSeal.NoScreenLine)]
    internal void A_KEYRING_THAT_IS_NOT_THERE_IS_SAID_IN_WORDS(KeyringService.State state, string line)
    {
        var ring = new Ring { Error = "secret-tool: The name is not activatable" };
        Assert.Equal(line, Assert.Throws<KeyringException>(() => new KeyringSeal(ring.Answer, "t", () => state).Ready()).Message);
    }

    [Fact]
    public void A_KEYRING_GATTO_STARTED_IS_ASKED_AGAIN()
    {
        var ring = new Ring { Error = "secret-tool: The name is not activatable" };
        var seal = new KeyringSeal(ring.Answer, "test-" + Guid.NewGuid().ToString("N"), () => { ring.Error = ""; return KeyringService.State.Started; });
        seal.Ready();
        Assert.Equal([1], seal.Unseal(seal.Seal([1]), "x.bin"));
    }

    //the first window ever shown, closed: gatto started the keyring, and its second answer was printed raw
    [Fact]
    public void A_KEYRING_GATTO_STARTED_CAN_BE_LOCKED_TOO()
    {
        var ring = new Ring { Error = "secret-tool: The name is not activatable" };
        var seal = new KeyringSeal(ring.Answer, "t", () => { ring.Error = "secret-tool: Can't find item at path /"; return KeyringService.State.Started; });
        Assert.Equal(KeyringSeal.LockedLine, Assert.Throws<KeyringException>(seal.Ready).Message);
    }

    //what the bus answers, and what gatto makes of it
    [Fact]
    public void KDES_KEYRING_IS_STARTED_BY_THE_NEWEST_NAME_THE_BUS_KNOWS_AND_ONLY_WITH_A_SCREEN()
    {
        var asked = new List<string>();
        var runs = false;
        string? Bus(string[] ask)
        {
            asked.Add(string.Join(' ', ask));
            if (ask[0] == "StartServiceByName") { runs = true; return "u 1"; }
            return ask[0] == "NameHasOwner" ? (runs ? "b true" : "b false") : "as 2 \"org.kde.kwalletd5\" \"org.kde.kwalletd6\"";
        }

        Assert.Equal(KeyringService.State.NoScreen, KeyringService.Open(Bus, screen: false, _ => { }));
        Assert.DoesNotContain(asked, a => a.StartsWith("Start", StringComparison.Ordinal));
        Assert.Equal(KeyringService.State.Started, KeyringService.Open(Bus, screen: true, _ => { }));
        Assert.Equal("StartServiceByName org.kde.kwalletd6", Assert.Single(asked, a => a.StartsWith("Start", StringComparison.Ordinal)));
        Assert.Equal(KeyringService.State.Answers, KeyringService.Open(Bus, screen: true, _ => { }));
        Assert.Equal(KeyringService.State.None, KeyringService.Open(a => a[0] == "ListActivatableNames" ? "as 1 \"org.example.other\"" : "b false", screen: true, _ => { }));
        //one the bus can start under the common name is installed, whatever made it fail
        Assert.Equal(KeyringService.State.Answers, KeyringService.Open(a => a[0] == "ListActivatableNames" ? "as 1 \"org.freedesktop.secrets\"" : "b false", screen: true, _ => { }));
        //it starts and never takes the common name, as with the service turned off
        Assert.Equal(KeyringService.State.Answers, KeyringService.Open(a => a[0] switch { "NameHasOwner" => "b false", "StartServiceByName" => "u 1", _ => "org.kde.kwalletd6" }, screen: true, _ => { }));
    }

    [Theory]
    [InlineData("busctl", "--user call org.freedesktop.DBus /org/freedesktop/DBus org.freedesktop.DBus StartServiceByName su org.kde.kwalletd6 0")]
    [InlineData("gdbus", "call --session --dest org.freedesktop.DBus --object-path /org/freedesktop/DBus --method org.freedesktop.DBus.StartServiceByName org.kde.kwalletd6 0")]
    public void THE_BUS_IS_ASKED_THROUGH_THE_TOOL_THE_MACHINE_HAS(string has, string line)
    {
        var ran = "";
        var ask = KeyringService.Bus((tool, args, _, _) => { ran = tool + "|" + string.Join(' ', args); return (0, "ok", ""); }, name => name == has ? "/x/" + name : null);
        Assert.Equal("ok", ask!(["StartServiceByName", "org.kde.kwalletd6"]));
        Assert.Equal($"/x/{has}|{line}", ran);
        Assert.Null(KeyringService.Bus((_, _, _, _) => null, _ => null));
    }

    [Fact]
    public void BYTES_GATTO_DID_NOT_SEAL_ARE_REFUSED() =>
        Assert.Throws<GattoConfigException>(() => New(new Ring()).Unseal([1, 2, 3], "x.bin"));

    //runs only when asked, since it writes one item to the real keyring. it takes a purpose of its own and the caller clears it
    [Fact]
    public void THE_REAL_KEYRING_KEEPS_THE_KEY()
    {
        if (Environment.GetEnvironmentVariable("GATTO_TEST_KEYRING") is not { Length: > 0 } purpose) return;
        var sealedBytes = new KeyringSeal(KeyringSeal.SystemKeyring, purpose).Seal([7, 8]);
        Assert.Equal([7, 8], new KeyringSeal(KeyringSeal.SystemKeyring, purpose).Unseal(sealedBytes, "x.bin"));
    }
}
