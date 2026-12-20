using Gatto.Cli.Setup.Tui;
using Gatto.Core;
using Gatto.Core.Acquire;
using Gatto.Repl.Input;
using Gatto.Roles.Serve;
using Gatto.Terminal;

namespace Gatto.Tests;

//what a Linux system does its own way, none of it tied to one distribution
public sealed class LinuxWaysTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gatto-linux-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

    [Fact]
    public void A_PROGRAM_IS_FOUND_WHEREVER_PATH_SAYS_AND_NEVER_BY_A_RELATIVE_ENTRY()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Directory.CreateDirectory(Path.Combine(_root, "nix", "store")).FullName;
        var tool = Path.Combine(store, "a-tool");
        File.WriteAllText(tool, "");
        Assert.Null(PathTool.Find("a-tool", store));   //not runnable
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(tool, PathTool.Find("a-tool", "/nowhere:" + store));
        Assert.Null(PathTool.Find("a-tool", Path.GetRelativePath(Environment.CurrentDirectory, store) + "::."));
    }

    [Theory]
    [InlineData("XDG_DOWNLOAD_DIR=\"$HOME/Transferências\"", "/home/u/Transferências")]
    [InlineData("# c\nXDG_DESKTOP_DIR=\"$HOME/D\"\nXDG_DOWNLOAD_DIR=\"/mnt/big/dl/\"\n", "/mnt/big/dl")]
    [InlineData("XDG_DOWNLOAD_DIR=\"$HOME/\"", null)]   //how the format turns a folder off
    [InlineData("XDG_DOWNLOAD_DIR=\"relative\"", null)]
    [InlineData("", null)]
    public void THE_DOWNLOADS_FOLDER_IS_THE_ONE_THE_DESKTOP_NAMES(string file, string? expected)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, ModelLocation.XdgDownloads(file, "/home/u"));
    }

    [Theory]
    [InlineData("/home/u/m.gguf", "/home")]
    [InlineData("/homes/x", "/")]
    [InlineData("/mnt/data2/x", "/")]
    [InlineData("/mnt/data/x", "/mnt/data")]
    public void A_PATH_BELONGS_TO_ITS_DEEPEST_MOUNT(string path, string mount) =>
        Assert.Equal(mount, Volume.Deepest(path, ["/", "/home", "/mnt/data"]));

    //a models folder is often a link to a bigger disk, and the room and the move are judged there
    [LinuxFact]
    public void A_LINKED_FOLDER_IS_ON_THE_DISK_IT_LEADS_TO()
    {
        var link = Path.Combine(_root, "models");
        Directory.CreateSymbolicLink(link, "/proc");
        Assert.Equal("/proc", Volume.Of(link));
        Assert.Equal("/proc", Volume.Of(Path.Combine(link, "not-there-yet", "m.gguf")));
        Assert.False(Volume.Same(link, _root));
        File.CreateSymbolicLink(Path.Combine(_root, "dead"), Path.Combine(_root, "nothing"));
        Assert.Equal(Volume.Of(_root), Volume.Of(Path.Combine(_root, "dead")));
    }

    [Theory]
    [InlineData("/srv/models", nameof(DoorInput.Path))]
    [InlineData("~/models", nameof(DoorInput.Path))]
    [InlineData("org/name", nameof(DoorInput.RepoId))]
    public void A_TYPED_LINUX_PATH_IS_A_PATH(string typed, string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(kind, TypedDoor.Classify(typed).ToString());
    }

    [Fact]
    public void A_TYPED_TILDE_IS_THE_HOME()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home + "/llama", LlamaAssetSteering.NormalizePath(" ~/llama "));
        Assert.Equal("~other/x", LlamaAssetSteering.NormalizePath("~other/x"));
    }

    [Theory]
    [InlineData("%r", "2:05 PM")]
    [InlineData("%I:%M:%S %p", "2:05 PM")]
    [InlineData("%T", "14:05")]
    [InlineData("%H:%M:%S", "14:05")]
    [InlineData(null, "14:05")]
    public void THE_CLOCK_FOLLOWS_THE_LOCALE(string? pattern, string shown) =>
        Assert.Equal(shown, LocalClock.LinuxFormat(new DateTime(2026, 1, 2, 14, 5, 9), pattern));

    [Fact]
    public void A_TITLE_CANNOT_SPEAK_TO_THE_TERMINAL() =>
        Assert.Equal("\x1b]2;ab]52;c;x\x07", TerminalTitle.Escape("a\x07" + "b\x1b]52;c;x\n"));

    [Theory]
    [InlineData(127, "llama-server: error while loading shared libraries: libgomp.so.1: cannot open shared object file", "libgomp.so.1")]
    [InlineData(1, "llama-server: /lib64/libc.so.6: version `GLIBC_2.38' not found (required by llama-server)", "GLIBC_2.38")]
    public void AN_ENGINE_THIS_SYSTEM_CANNOT_LOAD_SAYS_WHAT_IT_NEEDS(int exit, string stderr, string named)
    {
        var r = LlamaServerProbe.Interpret(exit, "", stderr, timedOut: false, vcRuntimeAbsent: false);
        Assert.Equal(ProbeShape.DllNotFound, r.Shape);
        Assert.Contains(named, r.Detail, StringComparison.Ordinal);
    }

    //the kernel answers no such file when the program's loader is what is missing
    [Fact]
    public void AN_ENGINE_BUILT_FOR_ANOTHER_KIND_OF_LINUX_IS_NOT_CALLED_A_BAD_PATH()
    {
        if (!OperatingSystem.IsLinux()) return;
        var exe = Path.Combine(_root, "llama-server");
        File.WriteAllText(exe, "#!/no/such/loader\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(ProbeShape.DllNotFound, LlamaServerProbe.Run(exe, TimeSpan.FromSeconds(5)).Shape);
        File.WriteAllText(exe, "no program at all\n");
        Assert.Equal(ProbeShape.DllNotFound, LlamaServerProbe.Run(exe, TimeSpan.FromSeconds(5)).Shape);
    }

    //a disk that allows no programs refuses with the same error as a loader that may not run, and no other build would help
    [LinuxFact]
    public void AN_ENGINE_THE_SYSTEM_REFUSES_TO_RUN_KEEPS_THE_REASON_IT_GAVE()
    {
        var (exe, loader) = (Path.Combine(_root, "llama-server"), Path.Combine(_root, "loader"));
        File.WriteAllText(loader, "");
        File.WriteAllText(exe, $"#!{loader}\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var r = LlamaServerProbe.Run(exe, TimeSpan.FromSeconds(5));
        Assert.Equal(ProbeShape.Failed, r.Shape);
        Assert.Contains("could not run", r.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_SYSTEM_WITH_ONLY_A_NEWER_OPENSSL_IS_TOLD_WHAT_TO_INSTALL()
    {
        Assert.Null(Gatto.Cli.LinuxNeeds.Missing(name => name == "libssl.so.3"));
        Assert.Contains("OpenSSL 3", Gatto.Cli.LinuxNeeds.Missing(name => name == "libssl.so.4")!, StringComparison.Ordinal);
        Assert.False(Gatto.Cli.LinuxNeeds.Connects(["--version"]));
        Assert.True(Gatto.Cli.LinuxNeeds.Connects([]));
    }

    [Fact]
    public void THE_WORDS_NAME_THE_SYSTEM_THEY_ARE_ON()
    {
        OsWords.SaysWindows.Value = false;
        Assert.Equal("llama-server", OsWords.Server);
        Assert.DoesNotContain("Windows", OsWords.Os, StringComparison.Ordinal);
        OsWords.SaysWindows.Value = true;
        Assert.Equal("llama-server.exe", OsWords.Server);
    }

    private static LinuxClipboardImages Clipboard(Dictionary<string, string> answers, string session, params string[] installed) => new(
        (program, args) => answers.TryGetValue(program + " " + args[^1], out var a) ? System.Text.Encoding.Latin1.GetBytes(a) : null,
        name => name == session ? "x" : null,
        name => installed.Contains(name) ? name : null);

    [Theory]
    [InlineData("WAYLAND_DISPLAY", "wl-paste", "wl-paste --list-types")]
    [InlineData("DISPLAY", "xclip", "xclip TARGETS")]
    public void AN_IMAGE_PASTES_ON_WAYLAND_AND_ON_X11(string session, string tool, string list)
    {
        var c = Clipboard(new() { [list] = "TARGETS\nimage/png\ntext/html\n", [tool + " image/png"] = "\x89PNG\r\n\x1a\nrest" }, session, "wl-paste", "xclip");
        var got = ImagePaste.Paste(c, _root);
        Assert.Null(got.Notice);
        Assert.Equal("image/png", Assert.Single(got.Candidates).MediaType);
        Assert.Equal(ClipboardImageKind.None, c.Hint());
    }

    [Fact]
    public void A_COPIED_FILE_IS_ITS_PATH()
    {
        var c = Clipboard(new() { ["wl-paste --list-types"] = "text/uri-list\nimage/png\n", ["wl-paste text/uri-list"] = "file:///tmp/a%20cat.png\r\nhttps://x.y/z.png\r\n" }, "WAYLAND_DISPLAY", "wl-paste");
        Assert.Equal(ClipboardImageKind.FileDrop, c.Available());
        Assert.Equal(["/tmp/a cat.png"], c.ReadFileDrop().Select(p => p.Replace('\\', '/')));
    }

    [Fact]
    public void WITHOUT_A_PROGRAM_TO_READ_IT_THE_PASTE_SAYS_WHICH_ONE() =>
        Assert.Contains("wl-clipboard", ImagePaste.Paste(Clipboard([], "WAYLAND_DISPLAY"), _root).Notice!, StringComparison.Ordinal);
}
