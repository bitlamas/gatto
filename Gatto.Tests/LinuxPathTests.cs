using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Gatto.Cli.Install;
using Gatto.Cli.Update;

namespace Gatto.Tests;

//every path is under a folder of the test's own, so no run reaches the real startup file
public sealed class LinuxPathTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("gatto-linux-command-").FullName;
    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string At(params string[] parts) => Path.Combine([_home, .. parts]);
    private string Installed => At(".local", "share", "gatto");

    private LinuxPath Command(string? path = "/usr/bin:/bin", string? shell = "/bin/bash")
    {
        Directory.CreateDirectory(Installed);
        File.WriteAllText(SelfInstall.ExeIn(Installed), "gatto");
        return new(_home, path, shell);
    }

    [LinuxFact]
    public void INSTALLED_THEN_REMOVED_THE_STARTUP_FILE_IS_WHAT_IT_WAS()
    {
        //bytes that are no UTF-8, and no line break at the end
        byte[] before = [.. Encoding.ASCII.GetBytes("alias x='y'\r\n#caf"), 0xE9];
        File.WriteAllBytes(At(".bashrc"), before);
        var command = Command();
        Assert.False(command.Finds(Installed));

        Assert.Null(command.Add(Installed));
        Assert.Null(command.Add(Installed));   //twice writes one line

        Assert.True(command.Finds(Installed));
        Assert.Equal("gatto", File.ReadAllText(At(".local", "bin", "gatto")));
        var lines = Encoding.Latin1.GetString(File.ReadAllBytes(At(".bashrc"))).Split('\n');
        Assert.Single(lines, l => l.StartsWith("export PATH=\"$HOME/.local/bin:$PATH\"", StringComparison.Ordinal));
        Assert.Equal([("the gatto command", At(".local", "bin", "gatto")), ("the line gatto added", At(".bashrc"))], command.Entries(Installed));

        File.AppendAllText(At(".bashrc"), "alias later='a line longer than the one gatto wrote above it, so what moves up overlaps itself'\r\nlast");
        Assert.Null((command with { Shell = "/usr/bin/zsh" }).Remove(Installed));   //the shell changed since
        Assert.Equal([.. before, .. "\nalias later='a line longer than the one gatto wrote above it, so what moves up overlaps itself'\r\nlast"u8], File.ReadAllBytes(At(".bashrc")));
        Assert.Null(new FileInfo(At(".local", "bin", "gatto")).LinkTarget);
        Assert.Empty(command.Entries(Installed));
    }

    [LinuxFact]
    public void A_TERMINAL_THAT_LOOKS_THERE_ALREADY_NEEDS_NO_LINE()
    {
        var command = Command(path: "/usr/bin:" + At(".local", "bin") + "/");
        Assert.Null(command.Add(Installed));
        Assert.True(command.Finds(Installed));
        Assert.False(File.Exists(At(".bashrc")));
    }

    [LinuxTheory]
    [InlineData("/usr/bin/zsh", ".zshrc")]
    [InlineData("/usr/bin/fish", ".config/fish/conf.d/gatto.fish")]
    [InlineData("/bin/dash", ".profile")]
    [InlineData(null, ".profile")]
    public void EACH_SHELL_GETS_THE_LINE_IN_ITS_OWN_FILE(string? shell, string file)
    {
        var command = Command(shell: shell);
        Assert.Null(command.Add(Installed));
        Assert.Equal(At(file), command.StartupFile);
        Assert.Contains("#added by gatto", File.ReadAllText(At(file)), StringComparison.Ordinal);
        Assert.Null(command.Remove(Installed));
        Assert.False(File.Exists(At(file)) && File.ReadAllText(At(file)).Length > 0);
    }

    //these read neither the line nor the file, and a line in ~/.profile made setup say a new terminal would find gatto
    [LinuxTheory]
    [InlineData("/bin/tcsh")]
    [InlineData("/usr/bin/nu")]
    public void A_SHELL_GATTO_DOES_NOT_KNOW_GETS_NO_LINE_AND_IS_TOLD(string shell)
    {
        var command = Command(shell: shell);
        Assert.Contains($"the startup file of {Path.GetFileName(shell)}. Put {At(".local", "bin")} on your PATH yourself", command.Add(Installed)!, StringComparison.Ordinal);
        Assert.False(command.Finds(Installed));
        Assert.False(File.Exists(At(".profile")));
        Assert.True((command with { SearchPath = At(".local", "bin") }).Finds(Installed));
    }

    //a command of that name is the user's, whether it is a file or a link to another gatto
    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_COMMAND_THAT_WAS_THERE_IS_LEFT_ALONE(bool link)
    {
        var command = Command();
        Directory.CreateDirectory(command.Bin);
        if (link) File.CreateSymbolicLink(command.Link, "/nowhere/gatto"); else File.WriteAllText(command.Link, "mine");

        Assert.Contains("was there already", command.Add(Installed)!, StringComparison.Ordinal);
        Assert.Null(command.Remove(Installed));

        if (link) Assert.Equal("/nowhere/gatto", new FileInfo(command.Link).LinkTarget); else Assert.Equal("mine", File.ReadAllText(command.Link));
        Assert.False(File.Exists(At(".bashrc")));
    }

    //a startup file another program manages is often read-only, and the sentence says what is left to do
    [LinuxFact]
    public void A_STARTUP_FILE_THAT_WILL_NOT_OPEN_IS_SAID()
    {
        Directory.CreateDirectory(At(".bashrc"));
        Assert.Contains("Put " + At(".local", "bin") + " on your PATH yourself", Command().Add(Installed)!, StringComparison.Ordinal);
    }

    [Fact]
    public void THE_UNINSTALL_MAP_NAMES_THE_COMMAND_THE_LINE_AND_THE_UNPACKED_FILES()
    {
        var map = Uninstall.Map("/h/gatto", "/h/.gatto", deleteHome: false, new InstallFacts(true, 10, OnPath: true,
            [("the gatto command", "/h/.local/bin/gatto"), ("the line gatto added", "/h/.bashrc")], "/h/.net/gatto"), null, []);
        Assert.Equal([SelfInstall.ExeIn("/h/gatto"), "/h/.net/gatto", "/h/.local/bin/gatto", "/h/.bashrc"], map.Where(i => i.Removed).Select(i => i.Where));
        Assert.DoesNotContain(map, i => i.What == "PATH entry");

        //another running copy loads its libraries from that folder
        var held = Uninstall.Map("/h/gatto", "/h/.gatto", deleteHome: false, new InstallFacts(true, 10, OnPath: false, Unpacked: "/h/.net/gatto", UnpackedHeld: true), null, []);
        Assert.Equal(UninstallMark.Stays, Assert.Single(held, i => i.Where == "/h/.net/gatto").Mark);
    }

    [LinuxTheory]
    [InlineData("gatto", true)]
    [InlineData("./gatto", true)]
    [InlineData("../gatto", false)]
    [InlineData("other/gatto", false)]
    public void THE_PROGRAM_COMES_OUT_OF_THE_LINUX_DOWNLOAD_READY_TO_RUN(string name, bool taken)
    {
        var archive = At("gatto-linux-x64.tar.gz");
        using (var tar = new TarWriter(new GZipStream(File.Create(archive), CompressionLevel.Fastest)))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream("program"u8.ToArray()), Mode = UnixFileMode.UserRead | UnixFileMode.UserExecute });

        var said = UpdateDownload.ExtractExe(archive, At("staged"));

        Assert.Equal(taken, said is null);
        Assert.Equal(taken, File.Exists(At("staged", "gatto")));
        if (taken && !OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(At("staged", "gatto")).HasFlag(UnixFileMode.UserExecute));
    }

    //an installed copy is asked for its version, and one that says nothing is an unknown version
    [LinuxFact]
    public void THE_INSTALLED_COPY_SAYS_ITS_OWN_VERSION()
    {
        Directory.CreateDirectory(Installed);
        var exe = SelfInstall.ExeIn(Installed);
        foreach (var (line, version) in new[] { ("echo 'gatto 1.2.3-rc (build abc)'", "1.2.3-rc"), ("echo other", null), ("exit 1", null) })
        {
            File.WriteAllText(exe, "#!/bin/sh\n" + line + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Equal(version, SelfInstall.InstalledVersion(Installed));
        }
    }
}
