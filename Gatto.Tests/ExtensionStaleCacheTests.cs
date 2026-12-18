using System.Text.Json;
using Gatto.Core.Tools;
using Gatto.Extensions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace Gatto.Tests;

//a DLL cached by another build of the host binds the surface that build had, so this build must not load it
[Collection("e2e")]
public sealed class ExtensionStaleCacheTests : IClassFixture<RoslynWarmupFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-ext-stale-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    //the result record as the previous build shipped it, three parameters, and just enough api around it for a script to compile
    private const string OldSurface = """
        using System;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        namespace Gatto.Core.Tools
        {
            public sealed record ToolResult(string Text, bool IsError = false, string Gloss = null);
            public interface IToolContext { }
        }
        namespace Gatto.Extensions
        {
            public sealed class GattoApi
            {
                public void Register(string name, string description, string parametersSchema,
                    Func<JsonElement, Gatto.Core.Tools.IToolContext, CancellationToken, Task<Gatto.Core.Tools.ToolResult>> execute,
                    bool readClass = false) { }
            }
            public sealed class ScriptGlobals { public GattoApi Gatto => null; }
        }
        """;

    private const string Script = """Gatto.Register("stale_tool", "s", "{\"type\":\"object\"}", (a, c, t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult("ok")));""";

    private static IEnumerable<MetadataReference> Framework() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var f && (f.StartsWith("System.", StringComparison.Ordinal) || f is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

    private static byte[] Emit(Compilation c)
    {
        using var ms = new MemoryStream();
        var r = c.Emit(ms);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return ms.ToArray();
    }

    //the script compiled against the old surface under this host's own assembly name and version, as the previous build emitted it
    private static byte[] StaleDll()
    {
        var version = typeof(ExtensionHost).Assembly.GetName().Version!.ToString();
        var surface = CSharpCompilation.Create(
            typeof(ExtensionHost).Assembly.GetName().Name,
            new[] { CSharpSyntaxTree.ParseText(OldSurface), CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{version}\")]") },
            Framework(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var refs = Framework().Append(MetadataReference.CreateFromImage(Emit(surface)));
        var script = CSharpCompilation.CreateScriptCompilation(
            "stale",
            CSharpSyntaxTree.ParseText(Script, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script)),
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, scriptClassName: "Submission#0"),
            returnType: typeof(object),
            globalsType: typeof(ScriptGlobals));
        return Emit(script);
    }

    private sealed class Ctx : IToolContext
    {
        public string Cwd => "C:\\cwd";
        public string HomePath => "C:\\home";
        public IUserPrompter? Prompter => null;
    }

    //the previous build keyed its cache with the same api, Roslyn and assembly versions this build carries
    [Fact]
    public async Task A_dll_cached_by_another_build_of_the_same_version_is_recompiled_and_removed()
    {
        File.WriteAllText(Path.Combine(_dir, "stale.csx"), Script);
        var src = ExtensionDiscovery.Discover(_dir).Single();
        var key = ExtensionDiscovery.ComputeHash(src, GattoApi.HostApiVersion,
            typeof(CSharpScript).Assembly.GetName().Version!.ToString(),
            typeof(ExtensionHost).Assembly.GetName().Version!.ToString())[..12];
        var cache = Directory.CreateDirectory(Path.Combine(_dir, ".cache")).FullName;
        var stale = Path.Combine(cache, $"stale-{key}.dll");
        File.WriteAllBytes(stale, StaleDll());
        var start = ExtensionHost.CompileCount;

        var diags = new List<string>();
        var loaded = ExtensionHost.LoadAll(_dir, ExtensionHostTests.NewApi(out _, out _), diags.Add);
        var tool = loaded.Single().Registrations.Tools.Single().Tool;
        var result = await tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement, new Ctx(), CancellationToken.None);

        Assert.Equal("ok", result.Text);
        Assert.Empty(diags);
        Assert.Equal(start + 1, ExtensionHost.CompileCount);
        Assert.False(File.Exists(stale));
    }

    private const string Quiet = "var unused = 1;";

    private string Plant(string fileName)
    {
        var cache = Directory.CreateDirectory(Path.Combine(_dir, ".cache")).FullName;
        var path = Path.Combine(cache, fileName);
        File.WriteAllBytes(path, [0x4d, 0x5a]);
        return path;
    }

    private List<string> Load(IReadOnlySet<string>? off = null, bool writeCache = true)
    {
        var diags = new List<string>();
        ExtensionHost.LoadAll(_dir, ExtensionHostTests.NewApi(out _, out _), diags.Add, off: off, writeCache: writeCache);
        return diags;
    }

    [Fact]
    public void A_launch_deletes_the_dll_of_a_name_with_no_source_beside_other_sources()
    {
        File.WriteAllText(Path.Combine(_dir, "kept.csx"), Quiet);
        var orphan = Plant("ghost-0123456789ab.dll");
        Assert.Empty(Load());
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public void A_launch_with_no_source_left_deletes_every_dll()
    {
        var orphan = Plant("ghost-0123456789ab.dll");
        Load();
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public void The_dll_of_a_dropped_name_with_a_dash_goes_while_the_shorter_name_is_a_source()
    {
        File.WriteAllText(Path.Combine(_dir, "a.csx"), Quiet);
        var dropped = Plant("a-b-0123456789ab.dll");
        Load();
        Assert.False(File.Exists(dropped));
    }

    //a compile of a once swept every a-*.dll and took the DLL of a live a-b, which is off here so no load maps its file and hides the delete
    [Fact]
    public void A_compile_of_a_leaves_the_dll_of_a_live_a_b()
    {
        File.WriteAllText(Path.Combine(_dir, "a.csx"), Quiet);
        File.WriteAllText(Path.Combine(_dir, "a-b.csx"), Quiet);
        var ab = Plant("a-b-0123456789ab.dll");
        var start = ExtensionHost.CompileCount;

        Load(off: new HashSet<string> { "a-b" });

        Assert.True(ExtensionHost.CompileCount > start, "a never compiled, so nothing was tested");
        Assert.True(File.Exists(ab));
    }

    [Fact]
    public void The_dll_of_a_source_that_exists_stays_while_it_is_off()
    {
        File.WriteAllText(Path.Combine(_dir, "kept.csx"), Quiet);
        var dll = Plant("kept-0123456789ab.dll");
        Load(off: new HashSet<string> { "kept" });
        Assert.True(File.Exists(dll));
    }

    [Fact]
    public void A_launch_that_writes_no_cache_deletes_nothing()
    {
        var orphan = Plant("ghost-0123456789ab.dll");
        Load(writeCache: false);
        Assert.True(File.Exists(orphan));
    }

    private static string ToolScript(string tool) =>
        "Gatto.Register(\"" + tool + "\", \"s\", \"{\\\"type\\\":\\\"object\\\"}\", (a, c, t) => System.Threading.Tasks.Task.FromResult(new Gatto.Core.Tools.ToolResult(\"ok\")));";

    //the key the host names a source's DLL by, built from the same three salts
    private static string HostKey(ExtensionSource src) => ExtensionDiscovery.ComputeHash(src, GattoApi.HostApiVersion,
        typeof(CSharpScript).Assembly.GetName().Version!.ToString(),
        typeof(ExtensionHost).Assembly.GetName().Version!.ToString() + "\0" + typeof(ExtensionHost).Assembly.ManifestModule.ModuleVersionId.ToString("N"))[..12];

    //a script compiled against this host as the host itself emits one, so it loads and holds the factory
    private static byte[] Compiled(string code)
    {
        var script = CSharpScript.Create(code, ScriptOptions.Default.WithReferences(typeof(GattoApi).Assembly, typeof(JsonElement).Assembly), typeof(ScriptGlobals));
        using var ms = new MemoryStream();
        Assert.True(script.GetCompilation().Emit(ms).Success);
        return ms.ToArray();
    }

    private string PlantAtTheHostsKey()
    {
        File.WriteAllText(Path.Combine(_dir, "real.csx"), ToolScript("real_tool"));
        var cache = Directory.CreateDirectory(Path.Combine(_dir, ".cache")).FullName;
        var planted = Path.Combine(cache, $"real-{HostKey(ExtensionDiscovery.Discover(_dir).Single())}.dll");
        File.WriteAllBytes(planted, Compiled(ToolScript("planted_tool")));
        return planted;
    }

    [Fact]
    public void A_CACHED_DLL_THIS_HOST_DID_NOT_EMIT_IS_NOT_RUN_AND_ITS_SOURCE_IS_COMPILED()
    {
        PlantAtTheHostsKey();
        var start = ExtensionHost.CompileCount;

        var loaded = ExtensionHost.LoadAll(_dir, ExtensionHostTests.NewApi(out _, out _), _ => { });

        Assert.Equal("real_tool", loaded.Single().Registrations.Tools.Single().Tool.Name);
        Assert.Equal(start + 1, ExtensionHost.CompileCount);
    }

    [Fact]
    public void A_LAUNCH_THAT_WRITES_NO_CACHE_RUNS_NO_UNRECORDED_DLL_AND_DELETES_NOTHING()
    {
        var planted = PlantAtTheHostsKey();

        var loaded = ExtensionHost.LoadAll(_dir, ExtensionHostTests.NewApi(out _, out _), _ => { }, writeCache: false);

        Assert.Equal("real_tool", loaded.Single().Registrations.Tools.Single().Tool.Name);
        Assert.True(File.Exists(planted));
        Assert.False(File.Exists(Path.Combine(_dir, ".cache", ".emitted.json")));
    }

    [Fact]
    public void A_DLL_THE_HOST_EMITTED_RUNS_AGAIN_WITH_NO_COMPILE_AND_NOT_ONCE_ITS_RECORD_IS_GONE()
    {
        File.WriteAllText(Path.Combine(_dir, "kept.csx"), ToolScript("kept_tool"));
        var start = ExtensionHost.CompileCount;
        Load();
        Load();
        Assert.Equal(start + 1, ExtensionHost.CompileCount);

        File.Delete(Path.Combine(_dir, ".cache", ".emitted.json"));
        Load();

        Assert.Equal(start + 2, ExtensionHost.CompileCount);
    }

    [Theory]
    [InlineData("a-0123456789ab.dll", "a", true)]
    [InlineData("A-0123456789ab.dll", "a", true)]
    [InlineData("a-b-0123456789ab.dll", "a", false)]
    [InlineData("a-b-0123456789ab.dll", "a-b", true)]
    [InlineData("a-0123456789AB.dll", "a", false)]
    [InlineData("a-0123456789a.dll", "a", false)]
    [InlineData("a-0123456789ab.dll.1f.tmp", "a", false)]
    [InlineData("ab0123456789ab.dll", "a", false)]
    public void A_cache_file_name_is_of_a_source_only_in_the_shape_the_host_writes(string file, string name, bool of) =>
        Assert.Equal(of, Gatto.Core.Repos.CacheName.IsOf(file, name));
}
