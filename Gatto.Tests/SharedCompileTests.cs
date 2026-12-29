using Gatto.Cli;
using Gatto.Extensions;
using Gatto.Tests.Fakes;

namespace Gatto.Tests;

[Collection("e2e")]
public sealed class SharedCompileTests : IDisposable
{
    private readonly string _cwd = Directory.CreateTempSubdirectory("gatto-shared-cwd-").FullName;
    private readonly string _origCwd = Environment.CurrentDirectory;
    private readonly TextWriter _origOut = Console.Out;
    private readonly TextWriter _origErr = Console.Error;

    public void Dispose()
    {
        Environment.CurrentDirectory = _origCwd;
        Console.SetOut(_origOut);
        Console.SetError(_origErr);
        Environment.SetEnvironmentVariable("GATTO_HOME", null);
    }

    //one answered prompt on a home nobody used before
    private async Task<string> Launch()
    {
        var home = Directory.CreateTempSubdirectory("gatto-shared-home-").FullName;
        await using var server = new FakeOpenAiServer();
        server.Enqueue(new FakeResponse(Frames:
        [
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n",
            "data: [DONE]\n\n",
        ]));
        File.WriteAllText(Path.Combine(home, "gatto.json"),
            $$$"""{"endpoints":{"x":{"base_url":"{{{server.BaseUrl}}}","context":8192,"models":["m"]}},"default_endpoint":"x","update_check":false}""");
        Environment.SetEnvironmentVariable("GATTO_HOME", home);
        Environment.CurrentDirectory = _cwd;
        Console.SetOut(new StringWriter());
        Console.SetError(new StringWriter());
        Assert.Equal(0, await GattoApp.RunAsync(["-p", "hi"]));
        return Path.Combine(home, "extensions", ".cache");
    }

    //hundreds of tests launch on a fresh home, and each compile of the shipped set is about a second of the suite
    [Fact]
    public async Task A_SECOND_FRESH_HOME_IN_ONE_RUN_COMPILES_NOTHING()
    {
        await Launch();
        var before = ExtensionHost.CompileCount;

        var cache = await Launch();

        Assert.Equal(before, ExtensionHost.CompileCount);
        Assert.False(Directory.Exists(cache));
    }

    //the shared folder is a seam of the test run, and a gatto someone runs has none
    [Fact]
    public async Task WITHOUT_THE_SHARED_FOLDER_A_FRESH_HOME_COMPILES_ITS_OWN()
    {
        var shared = GattoApp.CompiledDefault;
        GattoApp.CompiledDefault = null;
        try
        {
            var before = ExtensionHost.CompileCount;
            var cache = await Launch();
            Assert.Equal(before + 4, ExtensionHost.CompileCount);
            Assert.Equal(4, Directory.GetFiles(cache, "*.dll").Length);
        }
        finally { GattoApp.CompiledDefault = shared; }
    }
}
