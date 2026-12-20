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
            if (args[0] == "store" && OpensForAStore) Locked = false;
            if (Locked) return (1, "", args[0] == "store" ? "secret-tool: Cannot create an item in a locked collection" : "");
            if (args[^1].EndsWith("-check", StringComparison.Ordinal)) return (0, "", "");
            if (args[0] == "store") { Held = input; KeysStored++; return (0, "", ""); }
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
        Assert.Contains("x.bin", Assert.Throws<GattoConfigException>(() => seal.Unseal(one, "x.bin")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_LOST_KEY_IS_SAID_AND_NO_NEW_ONE_IS_MADE_BY_A_READ()
    {
        var ring = new Ring();
        var sealedBytes = New(ring).Seal([1]);
        ring.Held = null;

        Assert.Contains("log in again", Assert.Throws<GattoConfigException>(() => New(ring).Unseal(sealedBytes, "x.bin")).Message, StringComparison.Ordinal);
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

        Assert.Contains("locked", Assert.Throws<GattoConfigException>(() => New(ring).Seal([2])).Message, StringComparison.Ordinal);
        Assert.Contains("unlock it and try again", Assert.Throws<GattoConfigException>(() => New(ring).Unseal(sealedBytes, "x.bin")).Message, StringComparison.Ordinal);
        Assert.Equal(1, ring.KeysStored);
    }

    //a keyring that fails is not an empty one, or a new key would be stored over the one in use
    [Fact]
    public void A_KEYRING_THAT_DOES_NOT_ANSWER_IS_NEVER_READ_AS_EMPTY()
    {
        var ring = new Ring { Error = "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY" };
        Assert.Contains("autolaunch", Assert.Throws<GattoConfigException>(() => New(ring).Seal([1])).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ring.Calls, c => c.StartsWith("store", StringComparison.Ordinal));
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
