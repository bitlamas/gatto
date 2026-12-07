using Gatto.Cli.Launch;
using Gatto.Roles.Serve;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

public sealed class LaunchPickTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "gatto-launch-pick-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_home, recursive: true); } catch (Exception) { } }

    private static RunningInfo Up(string model, int port, int pid = 0) => new(model, port, "2026-09-15T12:00:00Z", pid);

    private sealed class Proc(int pid) : ServeManager.IServeProcess
    {
        public int Pid => pid;
        public bool HasExited => false;
        public string ProcessName => "llama-server";
        public void Kill() { }
    }

    //a manager over planted records, where only the pids listed are alive, so a record of any other pid reads dead
    private ServeManager Over(params int[] alive) =>
        new(_home, Path.Combine(_home, "llama-server.exe"), pid => alive.Contains(pid) ? new Proc(pid) : null);

    private void Record(string model, int port, int pid) =>
        ServeRecords.Plant(_home, model, $$"""{"pid":{{pid}},"model":"{{model}}","port":{{port}},"started":"2026-09-15T12:00:00Z"}""");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void THE_WANTED_MODEL_UP_IS_REACHED_AT_ITS_RECORDS_PORT(bool named) =>
        Assert.Equal(new LaunchChoice("a", 41702, false), LaunchPick.Decide(named, "a", [Up("b", 41701), Up("a", 41702)]));

    [Fact]
    public void NAMED_AND_DOWN_BESIDE_TWO_OTHERS_KEEPS_THE_MODEL_AND_IGNORES_THE_OTHERS() =>
        Assert.Equal(new LaunchChoice("a", null, true), LaunchPick.Decide(true, "a", [Up("b", 41701), Up("c", 41702)]));

    [Fact]
    public void NAMED_AND_DOWN_WITH_NOTHING_UP_STILL_IGNORES_ANOTHER_MODELS_ANSWER() =>
        Assert.Equal(new LaunchChoice("a", null, true), LaunchPick.Decide(true, "a", []));

    [Fact]
    public void NOT_NAMED_WITH_NOTHING_UP_IS_THE_PLAIN_LAUNCH() =>
        Assert.Equal(new LaunchChoice("a", null, false), LaunchPick.Decide(false, "a", []));

    [Fact]
    public void NOT_NAMED_WITH_ONE_OTHER_UP_ADOPTS_IT_AT_ITS_RECORDS_PORT() =>
        Assert.Equal(new LaunchChoice("b", 41703, false), LaunchPick.Decide(false, "a", [Up("b", 41703)]));

    [Fact]
    public void NOT_NAMED_WITH_TWO_OTHERS_UP_KEEPS_THE_MODEL_AND_IGNORES_THE_OTHERS() =>
        Assert.Equal(new LaunchChoice("a", null, true), LaunchPick.Decide(false, "a", [Up("b", 41701), Up("c", 41702)]));

    [Fact]
    public void AN_ID_DIFFERING_ONLY_IN_CASE_IS_ANOTHER_MODEL() =>
        Assert.Equal(new LaunchChoice("a", null, true), LaunchPick.Decide(true, "a", [Up("A", 41701)]));

    [Fact]
    public void THE_WANTED_MODEL_STILL_LOADING_IS_UP()
    {
        //a live pid whose server answers no health read is in the list, since the list reads no port
        Record("a", 41704, 4301);

        var up = Over(4301).Running();

        Assert.Equal(new LaunchChoice("a", 41704, false), LaunchPick.Decide(true, "a", up));
    }

    [Fact]
    public void A_DEAD_RECORD_OF_THE_WANTED_MODEL_IS_DOWN()
    {
        Record("a", 41705, 4302);

        var up = Over().Running();

        Assert.Equal(new LaunchChoice("a", null, false), LaunchPick.Decide(false, "a", up));
    }
}
