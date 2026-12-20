using Gatto.Cli;
using Gatto.Cli.Install;

namespace Gatto.Tests;

//install mechanics against a real filesystem, as far as the windows seams allow a test
public class SelfInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gatto-install-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string MakeExe(string name, string content = "v1")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    [Fact]
    public void RUNNING_FROM_THE_INSTALL_FOLDER_IS_INSTALLED_whatever_else_is_true()
    {
        var target = Path.Combine(_dir, "gatto.exe");

        Assert.Equal(InstallState.Installed,
            SelfInstall.Probe(_dir, target, installedExeExists: true, dirOnPath: false, frameworkDependent: false));
    }

    [Fact]
    public void INSTALLED_BUT_NOT_ON_PATH_IS_ITS_OWN_STATE()
    {
        //installed but not on the path is its own state, from a new terminal the command still fails
        Assert.Equal(InstallState.InstalledButNotOnPath,
            SelfInstall.Probe(_dir, @"D:\Downloads\gatto.exe", installedExeExists: true, dirOnPath: false, frameworkDependent: false));
    }

    [Fact]
    public void AN_INSTALLED_AND_REACHABLE_COPY_NEEDS_NO_OFFER()
    {
        Assert.Equal(InstallState.AlreadyInstalledElsewhere,
            SelfInstall.Probe(_dir, @"D:\Downloads\gatto.exe", installedExeExists: true, dirOnPath: true, frameworkDependent: false));
    }

    [Fact]
    public void NOTHING_INSTALLED_IS_THE_OFFER_CASE()
    {
        Assert.Equal(InstallState.NotInstalled,
            SelfInstall.Probe(_dir, @"D:\Downloads\gatto.exe", installedExeExists: false, dirOnPath: false, frameworkDependent: false));
    }

    [Fact]
    public void APPLY_COPIES_THE_ARTIFACT_INTO_PLACE()
    {
        var source = MakeExe("source.exe", "the new build");
        var into = Path.Combine(_dir, "install");

        Assert.Null(SelfInstall.Apply(source, into));

        Assert.Equal("the new build", File.ReadAllText(SelfInstall.ExeIn(into)));
    }

    [Fact]
    public void REINSTALLING_MOVES_THE_PREDECESSOR_ASIDE_rather_than_overwriting_it()
    {
        //a running exe can be copied and renamed on windows but not deleted or overwritten, so the old copy steps aside
        var into = Path.Combine(_dir, "install");
        Assert.Null(SelfInstall.Apply(MakeExe("v1.exe", "old build"), into));
        var source2 = MakeExe("v2.exe", "new build");

        Assert.Null(SelfInstall.Apply(source2, into));

        Assert.Equal("new build", File.ReadAllText(SelfInstall.ExeIn(into)));
        Assert.Equal("old build", File.ReadAllText(SelfInstall.ExeIn(into) + ".old-1"));
    }

    [WindowsFact]
    public void THE_SWEEP_REMOVES_EVERY_FREE_ASIDE_and_leaves_a_held_one_and_a_bare_old()
    {
        var into = Path.Combine(_dir, "install");
        Assert.Null(SelfInstall.Apply(MakeExe("v1.exe"), into));
        Assert.Null(SelfInstall.Apply(MakeExe("v2.exe"), into));
        var first = SelfInstall.ExeIn(into) + ".old-1";
        Assert.True(File.Exists(first));
        Assert.Null(SelfInstall.Apply(MakeExe("v3.exe"), into));
        var second = SelfInstall.ExeIn(into) + ".old-2";
        Assert.True(File.Exists(second));
        var bare = SelfInstall.ExeIn(into) + ".old";
        File.WriteAllText(bare, "from the old scheme");
        var named = SelfInstall.ExeIn(into) + ".old-x";
        File.WriteAllText(named, "not a numbered aside");

        using (var held = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.None))
            SelfInstall.SweepOld(into);

        //the free aside goes, a held one, the bare name from the retired scheme and a name with no number stay
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(bare));
        Assert.True(File.Exists(named));

        //the sweep runs on every launch, so on a clean or missing folder it must be quiet and harmless
        SelfInstall.SweepOld(into);
        SelfInstall.SweepOld(Path.Combine(_dir, "never-existed"));
    }

    [Fact]
    public void AN_INSTALL_SUCCEEDS_WHILE_A_HELD_ASIDE_KEEPS_ITS_OLD_BUILD()
    {
        //an older process holds its aside open, so the install moves the target to the next free name rather than failing
        var into = Path.Combine(_dir, "install");
        Assert.Null(SelfInstall.Apply(MakeExe("v1.exe", "one"), into));
        Assert.Null(SelfInstall.Apply(MakeExe("v2.exe", "two"), into));

        using (var held = new FileStream(SelfInstall.ExeIn(into) + ".old-1", FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(SelfInstall.Apply(MakeExe("v3.exe", "three"), into));

        Assert.Equal("three", File.ReadAllText(SelfInstall.ExeIn(into)));
        Assert.Equal("one", File.ReadAllText(SelfInstall.ExeIn(into) + ".old-1"));
        Assert.Equal("two", File.ReadAllText(SelfInstall.ExeIn(into) + ".old-2"));
    }

    [Fact]
    public void A_MISSING_SOURCE_IS_REPORTED_not_thrown()
    {
        var problem = SelfInstall.Apply(Path.Combine(_dir, "nope.exe"), Path.Combine(_dir, "install"));

        Assert.NotNull(problem);
        Assert.Contains("couldn't install", problem);
    }

    //a framework-dependent build has nothing to offer, copying its exe yields a launcher with nothing to launch
    [Theory]
    [InlineData(false, false)]   //nothing installed, so a normal build would offer an install.
    [InlineData(true, false)]    //installed but not on the path, so a normal build would offer to finish.
    public void A_DEV_BUILD_IS_NOT_OFFERED_AN_INSTALL(bool installedExeExists, bool dirOnPath)
    {
        Assert.Equal(
            InstallState.DevBuild,
            SelfInstall.Probe(_dir, @"D:\src\gatto\bin\gatto.exe", installedExeExists, dirOnPath,
                frameworkDependent: true));
    }

    //a dev build already installed elsewhere keeps its own state, which is the truer answer
    [Fact]
    public void A_DEV_BUILD_ALREADY_INSTALLED_ELSEWHERE_KEEPS_ITS_OWN_STATE()
    {
        Assert.Equal(
            InstallState.AlreadyInstalledElsewhere,
            SelfInstall.Probe(_dir, @"D:\src\gatto\bin\gatto.exe", installedExeExists: true,
                dirOnPath: true, frameworkDependent: true));
    }

    //a dev build is detected by the dll beside the exe, which dotnet build produces and a self-contained publish does not
    [Fact]
    public void THE_DLL_BESIDE_THE_EXE_IS_WHAT_MAKES_IT_A_DEV_BUILD()
    {
        var exe = Path.Combine(_dir, "gatto.exe");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(exe, "launcher");

        Assert.False(SelfInstall.IsFrameworkDependent(exe));   //a release artifact is one file.

        File.WriteAllText(Path.Combine(_dir, "gatto.dll"), "managed");
        Assert.True(SelfInstall.IsFrameworkDependent(exe));    //a dev build needs its folder.
    }

    //the refusal lives in Apply itself, so a caller that skipped the probe still cannot install a gatto that will not start
    [Fact]
    public void APPLY_REFUSES_A_DEV_BUILD_EVEN_IF_NOBODY_ASKED_THE_PROBE()
    {
        var source = Path.Combine(_dir, "src", "gatto.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "launcher");
        File.WriteAllText(Path.ChangeExtension(source, ".dll"), "managed");

        var target = Path.Combine(_dir, "installed");
        var problem = SelfInstall.Apply(source, target);

        Assert.NotNull(problem);
        Assert.Contains("development build", problem, StringComparison.Ordinal);
        //it must refuse before writing, a half-install left behind is worse than the copy it prevented
        Assert.False(File.Exists(SelfInstall.ExeIn(target)));
    }

    //both install paths place the identical file set, so this one places only the exe and the decoys beside it prove it
    [Fact]
    public void APPLY_PLACES_EXACTLY_THE_EXE_even_with_the_release_documents_beside_it()
    {
        var src = Directory.CreateTempSubdirectory("gatto-src-").FullName;
        var dst = Directory.CreateTempSubdirectory("gatto-dst-").FullName;
        try
        {
            var exe = Path.Combine(src, "gatto.exe");
            File.WriteAllText(exe, "the binary");
            foreach (var decoy in new[] { "LICENSE", "README.md", "gatto.pdb" })
                File.WriteAllText(Path.Combine(src, decoy), "not the binary");

            Assert.Null(SelfInstall.Apply(exe, dst));

            Assert.Equal([Path.GetFileName(SelfInstall.ExeIn(dst))], Directory.GetFiles(dst).Select(f => Path.GetFileName(f)!).ToArray());
            Assert.Equal("the binary", File.ReadAllText(SelfInstall.ExeIn(dst)));
        }
        finally
        {
            try { Directory.Delete(src, true); } catch { }
            try { Directory.Delete(dst, true); } catch { }
        }
    }

    //a home with no .local/share yet once turned the folder into a relative path
    [Fact]
    public void THE_INSTALL_FOLDER_IS_A_FULL_PATH() => Assert.True(Path.IsPathRooted(SelfInstall.DefaultDir()));

    //an open file can be deleted here, so the sweep leaves only the names that are not an aside
    [LinuxFact]
    public void THE_SWEEP_REMOVES_EVERY_ASIDE_AND_LEAVES_A_BARE_OLD()
    {
        var into = Path.Combine(_dir, "install");
        foreach (var v in new[] { "v1", "v2", "v3" }) Assert.Null(SelfInstall.Apply(MakeExe(v), into));
        var exe = SelfInstall.ExeIn(into);
        File.WriteAllText(exe + ".old", "from the old scheme");
        File.WriteAllText(exe + ".old-x", "not a numbered aside");
        File.WriteAllText(exe + ".old-7", "a numbered aside");

        SelfInstall.SweepOld(into);

        Assert.Equal([exe, exe + ".old", exe + ".old-x"], Directory.GetFiles(into).Where(f => f.StartsWith(exe, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    //no helper waits for the exit on Linux, and the folder is gone when the deed returns
    [LinuxFact]
    public void AN_UNINSTALL_REMOVES_THE_INSTALL_FOLDER()
    {
        var dir = Directory.CreateTempSubdirectory("gatto-gone-").FullName;
        var unpacked = Directory.CreateDirectory(Path.Combine(_dir, "unpacked", "abc")).Parent!.FullName;
        File.WriteAllText(SelfInstall.ExeIn(dir), "x");
        UninstallCommand.ArmSweeper(dir, unpacked);
        Assert.False(Directory.Exists(dir));
        Assert.False(Directory.Exists(unpacked));
        UninstallCommand.ArmSweeper(dir, null);   //a home that held it went first
    }

    //the folder can be gatto's home too, and a user who kept their settings lost them with it
    [LinuxFact]
    public void AN_UNINSTALL_LEAVES_WHAT_GATTO_DID_NOT_INSTALL()
    {
        var dir = Held();
        UninstallCommand.ArmSweeper(dir, null);
        Assert.Equal(["gatto.json", "secrets"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    //the same through the shell that does it on Windows, which here has no process to wait for
    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void THE_WINDOWS_REMOVAL_TAKES_THE_SAME_FILES(bool held)
    {
        var dir = held ? Held() : Directory.CreateDirectory(Path.Combine(_dir, "it's alone")).FullName;
        File.WriteAllText(SelfInstall.ExeIn(dir), "x");
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -Command \"{UninstallCommand.RemovalScript(int.MaxValue, dir)}\"", UseShellExecute = false, CreateNoWindow = true,
        })!;
        Assert.True(p.WaitForExit(60_000));
        if (held) Assert.Equal(["gatto.json", "secrets"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        else Assert.False(Directory.Exists(dir));
    }

    private string Held()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "it's held")).FullName;
        File.WriteAllText(SelfInstall.ExeIn(dir), "x");
        File.WriteAllText(SelfInstall.ExeIn(dir) + ".old-1", "x");
        File.WriteAllText(Path.Combine(dir, "gatto.json"), "{}");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "secrets")).FullName, "a.bin"), "x");
        return dir;
    }
}
