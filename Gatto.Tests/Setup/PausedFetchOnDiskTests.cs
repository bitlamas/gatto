using Gatto.Cli.Setup;
using Gatto.Core.Acquire;
using Gatto.Core.Home;
using Gatto.Terminal;

namespace Gatto.Tests.Setup;

//the real probe over a real folder, since the record, the partials and the free bytes all live on disk
public class PausedFetchOnDiskTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-paused-").FullName;

    public void Dispose() { try { Directory.Delete(_home, true); } catch (Exception) { } }

    private const string One = "m-00001-of-00002.gguf", Two = "m-00002-of-00002.gguf", Eye = "mmproj-m.gguf";

    private string Folder => Path.Combine(_home, "weights", "m");

    private static HubFile File_(string name, long bytes) => new(name, bytes, new string('a', 64));

    //shard one is whole, shard two stopped at 40 of 200 bytes and the encoder never started
    private LiveSetupProbes Paused()
    {
        GattoHome.EnsureInitialized(_home);
        Directory.CreateDirectory(Folder);
        File.WriteAllText(HubFetch.RecordPath(Folder), System.Text.Json.JsonSerializer.Serialize(
            new HubFetch.FetchRecord("o/m-GGUF", [File_(One, 1000), File_(Two, 200)], [File_(Eye, 30)])));
        File.WriteAllBytes(Path.Combine(Folder, One), new byte[1000]);
        File.WriteAllBytes(HubFetch.PartPath(Folder, Two), new byte[40]);
        return new LiveSetupProbes(_home, GlyphSet.Unicode, TextWriter.Null);
    }

    [Fact]
    public void A_RESUME_OFFERS_THE_WEIGHTS_AND_THE_ENCODER()
    {
        using var probes = Paused();

        var paused = Assert.Single(probes.PausedFetches());
        Assert.Equal((1040, 1230), (paused.Done, paused.Total));

        var offer = probes.ResumeOffer(paused)!;
        Assert.Equal([One, Two], offer.Weights.Members.Select(m => m.FileName));
        Assert.Equal(Eye, Assert.Single(offer.Projector!.Members).FileName);
        Assert.Equal(1200, offer.Weights.Bytes);
        Assert.Equal(1040, probes.FetchedBytes(offer));
    }

    //paused inside the encoder the weights are whole, and the encoder must not come back as the model
    [Fact]
    public void A_FETCH_PAUSED_IN_THE_ENCODER_STILL_OFFERS_THE_WEIGHTS_AS_THE_MODEL()
    {
        using var probes = Paused();
        File.Move(HubFetch.PartPath(Folder, Two), Path.Combine(Folder, Two));
        File.WriteAllBytes(HubFetch.PartPath(Folder, Eye), new byte[10]);

        var offer = probes.ResumeOffer(Assert.Single(probes.PausedFetches()))!;

        Assert.Equal(One, offer.Weights.FileName);
        Assert.Equal(Eye, offer.Projector!.FileName);
    }

    //the closing record reads the default from the config, in the form this version writes
    [Fact]
    public void THE_DEFAULT_IS_READ_FROM_THE_CONFIG()
    {
        GattoHome.EnsureInitialized(_home);
        using var probes = new LiveSetupProbes(_home, GlyphSet.Unicode, TextWriter.Null);
        Assert.Null(probes.DefaultModelId());

        CompanionDefaults.SetModel(_home, endpoint: "local", owner: null, modelId: "some-model");

        Assert.Equal("some-model", probes.DefaultModelId());
    }
}
