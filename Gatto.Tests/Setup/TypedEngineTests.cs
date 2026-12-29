using Gatto.Cli.Setup;
using Gatto.Cli.Setup.Shelves;
using Gatto.Core.Acquire;
using Gatto.Tests.Fakes;
using Gatto.Tests.Setup.Tui;

namespace Gatto.Tests.Setup;

//the engine the record and the config name is the one that ran, whichever screen named another before it
public class TypedEngineTests
{
    private static readonly string Typed = OsPath.Of(@"C:\new\llama-server.exe");
    private static readonly string Broken = OsPath.Of(@"C:\broken\llama-server.exe");

    private static SetupFlow AtTheEngine()
    {
        var flow = new SetupFlow(DoneRenderTests.Machine(consent: true, verify: p => p == Broken
            ? new(ProbeShape.NotClassic, "d")
            : new(ProbeShape.ClassicServer, "d", Build: p == Typed ? "12000" : "9500", Ran: p)));
        Assert.Equal(SetupFlow.FoundKey, ScreenKey.Of(flow.StartPastOpening()));
        return flow;
    }

    //the record has rows only once something is written, so the walk goes on until the model lands
    private static string Engine(SetupFlow flow)
    {
        flow.Answer("0");
        flow.Answer(SetupFlow.ModelFetchNow);
        flow.Answer(SetupFlow.Landed);
        flow.Answer(SetupFlow.ModelArrivedNext);
        while (flow.NeedsWritesApplied) flow.ResumeAfterWrites("gemma-4-26B-A4B-it");
        return Assert.Single(flow.LeavingRows, r => r.Text.StartsWith("engine", StringComparison.Ordinal)).Text;
    }

    [Fact]
    public void A_TYPED_ENGINE_IS_RECORDED_WITH_ITS_OWN_BUILD()
    {
        var flow = AtTheEngine();

        flow.Answer(ShelfControls.TypedAnswer(Typed));

        Assert.Equal(Typed, flow.Writes.LlamaServer);
        Assert.Contains("b12000", Engine(flow), StringComparison.Ordinal);
    }

    //the failed path was held in the found engine's place, so the use-it after a step back wrote it
    [Fact]
    public void A_STEP_BACK_FROM_A_PATH_THAT_FAILED_USES_THE_ENGINE_ON_THE_SCREEN()
    {
        var flow = AtTheEngine();
        flow.Answer(ShelfControls.TypedAnswer(Broken));

        var back = Assert.IsType<SetupScreen.Choice>(flow.Answer(SetupFlow.BackKey));
        Assert.Equal(SetupFlow.FoundKey, back.Key);
        flow.Answer(SetupFlow.FoundUse);

        Assert.NotEqual(Broken, flow.Writes.LlamaServer);
        Assert.Contains("b9500", Engine(flow), StringComparison.Ordinal);
    }
}
