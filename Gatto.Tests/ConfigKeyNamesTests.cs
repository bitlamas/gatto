using Gatto.Core;
using Gatto.Core.Home;

namespace Gatto.Tests;

//a setting that lives in a section is refused outside it as any unknown key is, and a section given a bare value is refused too
public class ConfigKeyNamesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-keys-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (Exception) { }
    }

    private GattoConfig Load(string extra)
    {
        File.WriteAllText(Path.Combine(_home, "gatto.json"),
            """{"endpoints":{"local":{"base_url":"http://x"}},"default_endpoint":"local",""" + extra + "}");
        return GattoConfig.Load(_home);
    }

    [Theory]
    [InlineData("default_model", "\"m\"")]
    [InlineData("regions", "\"off\"")]
    [InlineData("inbox_pause", "true")]
    [InlineData("sandbox_grants", "[]")]
    [InlineData("wheel_lines", "3")]
    [InlineData("copy_on_select", "true")]
    [InlineData("extensions_off", "[]")]
    [InlineData("extension_repos", "[]")]
    [InlineData("dump_on_exit", "true")]
    [InlineData("stop_server_on_exit", "true")]
    public void AN_OLD_NAME_IS_AN_UNKNOWN_KEY(string key, string value)
    {
        var ex = Assert.Throws<GattoConfigException>(() => Load($"\"{key}\":{value}"));
        Assert.StartsWith($"unknown key in gatto.json: {key} ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_OLD_NAME_OF_THE_SEARCH_KEY_IS_AN_UNKNOWN_KEY_OF_ITS_SECTION()
    {
        var ex = Assert.Throws<GattoConfigException>(() => Load("""
            "search":{"providers":["tavily"],"tavily":{"apiKey":"k"}}
            """));
        Assert.StartsWith("unknown key in gatto.json search.tavily: apiKey ", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inbox", "true")]
    [InlineData("sandbox", "true")]
    [InlineData("mouse", "false")]
    [InlineData("extensions", "[]")]
    [InlineData("on_exit", "true")]
    public void A_SECTION_GIVEN_A_BARE_VALUE_OR_A_KEY_IT_DOES_NOT_HOLD_IS_REFUSED(string section, string bare)
    {
        var ex = Assert.Throws<GattoConfigException>(() => Load($"\"{section}\":{bare}"));
        Assert.Contains($"\"{section}\" with the wrong type", ex.Message, StringComparison.Ordinal);

        ex = Assert.Throws<GattoConfigException>(() => Load($"\"{section}\":{{\"surprise\":1}}"));
        Assert.StartsWith($"unknown key in gatto.json {section}: surprise ", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"on\"")]
    [InlineData("\"off\"")]
    public void THINK_TAKES_TRUE_OR_FALSE_AND_NO_WORD(string value)
    {
        var ex = Assert.Throws<GattoConfigException>(() => Load($"\"think\":{value}"));
        Assert.Contains("\"think\"", ex.Message, StringComparison.Ordinal);
    }
}
