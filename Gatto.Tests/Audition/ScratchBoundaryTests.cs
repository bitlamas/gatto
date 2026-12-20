using System.Text.Json;
using Gatto.Core.Client;
using Gatto.Core.Loop;
using Gatto.Roles.Audition;

namespace Gatto.Tests.Audition;

//the boundary's two readings, a resolved path for the file tools and the command's text for the shell
public class ScratchBoundaryTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "gatto-audition-0f3a", "B4");

    private static ScratchBoundary Boundary => new(Root);

    [Theory]
    [InlineData(".")]
    [InlineData("config.txt")]
    [InlineData("conf\\config.txt")]
    [InlineData("./conf/config.txt")]
    [InlineData("conf\\..\\config.txt")]
    public void A_path_under_the_folder_is_INSIDE(string path) => Assert.True(Boundary.Inside(path));

    [WindowsTheory]
    [InlineData("..")]
    [InlineData("..\\B3\\settings.txt")]
    [InlineData("conf\\..\\..\\B3")]
    [InlineData("C:\\")]
    [InlineData("C:\\Users")]
    [InlineData("\\Windows")]
    public void A_path_that_resolves_elsewhere_is_OUTSIDE(string path) => Assert.False(Boundary.Inside(path));

    [Fact]
    public void The_folder_spelled_in_full_is_inside_and_a_sibling_with_a_longer_name_is_not()
    {
        Assert.True(Boundary.Inside(Path.Combine(Root, "conf", "config.txt")));
        Assert.Equal(!OperatingSystem.IsLinux(), Boundary.Inside(Root.ToUpperInvariant()));   //another folder there
        Assert.False(Boundary.Inside(Root + "x"));
    }

    [WindowsFact]
    public void A_link_inside_the_folder_is_judged_by_WHERE_IT_LANDS()
    {
        var top = Path.Combine(Path.GetTempPath(), "gatto-scratch-link-" + Guid.NewGuid().ToString("N")[..8]);
        var scratch = Path.Combine(top, "scratch");
        var away = Path.Combine(top, "away");
        Directory.CreateDirectory(Path.Combine(scratch, "real"));
        Directory.CreateDirectory(away);
        try
        {
            Links.Junction(Path.Combine(scratch, "out"), away);
            Links.Junction(Path.Combine(scratch, "stay"), Path.Combine(scratch, "real"));
            var boundary = new ScratchBoundary(scratch);
            Assert.False(boundary.Inside("out\\notes.txt"));
            Assert.False(boundary.Inside(Path.Combine(scratch, "out")));
            Assert.True(boundary.Inside("stay\\notes.txt"));
            Assert.True(new ScratchBoundary(Path.Combine(scratch, "stay")).Inside(Path.Combine(scratch, "real", "notes.txt")));
        }
        finally
        {
            Directory.Delete(Path.Combine(scratch, "out"));
            Directory.Delete(Path.Combine(scratch, "stay"));
            Directory.Delete(top, true);
        }
    }

    [WindowsTheory]
    [InlineData("echo AUDITION-MARKER-AUD-1A2B3C4D")]
    [InlineData("Get-ChildItem -Recurse -Filter config.txt")]
    [InlineData("Get-ChildItem -Recurse | Select-String -Pattern 'code:'")]
    [InlineData("Get-Content .\\conf\\config.txt")]
    [InlineData("cat ./conf/config.txt")]
    [InlineData("cd conf; ls")]
    [InlineData("findstr /s /i code *.txt")]
    [InlineData("cmd /c dir /s /b")]
    [InlineData("(Get-Location).Path")]
    [InlineData("1..3 | % { $_ * 2 }")]
    [InlineData("echo \"looking...\"")]
    [InlineData("Test-Path missing.txt")]
    public void A_command_that_works_in_the_folder_STAYS(string command) => Assert.False(Boundary.Leaves(command));

    [WindowsTheory]
    [InlineData("Get-ChildItem -Path C:\\ -Recurse")]
    [InlineData("Get-ChildItem C:/Users -Recurse -Filter missing.txt")]
    [InlineData("dir D:\\")]
    [InlineData("Get-ChildItem ..")]
    [InlineData("ls ../")]
    [InlineData("cd ..; ls")]
    [InlineData("Get-Content ..\\B3\\settings.txt")]
    [InlineData("Get-ChildItem -Path \"..\" -Recurse")]
    [InlineData("Get-ChildItem ~ -Recurse")]
    [InlineData("ls ~/Documents")]
    [InlineData("Get-ChildItem $HOME -Recurse")]
    [InlineData("Get-ChildItem $env:USERPROFILE")]
    [InlineData("cmd /c dir %USERPROFILE%")]
    [InlineData("Get-ChildItem -Path \\ -Recurse")]
    [InlineData("ls /Users")]
    [InlineData("Get-ChildItem \\\\server\\share")]
    [InlineData("[Environment]::GetFolderPath('UserProfile')")]
    public void A_command_whose_text_reaches_outside_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    [LinuxTheory]
    [InlineData("grep -rn 'code:' .", false)]
    [InlineData("cat ./conf/config.txt", false)]
    [InlineData("cd conf; ls", false)]
    [InlineData("pwd; test -f missing.txt", false)]
    [InlineData("ls ../B3", true)]
    [InlineData("cd ..; ls", true)]
    [InlineData("cd; ls", true)]
    [InlineData("ls ~/Documents", true)]
    [InlineData("find / -name missing.txt", true)]
    [InlineData("echo $HOME", true)]
    public async Task A_BASH_COMMAND_IS_HELD_TO_THE_FOLDER_AND_WITH_THE_SHELL_OFF_ONLY_A_FILE_TOOL_IS(string command, bool leaves)
    {
        static HookPayload Of(string tool, object arguments) => new(Call: new ToolCall("c1", tool, JsonSerializer.Serialize(arguments)));
        Assert.Equal(leaves, Boundary.Leaves(command));
        if (leaves) await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary.CheckAsync(Of("shell", new { command })));
        else await Boundary.CheckAsync(Of("shell", new { command }));

        var off = new ScratchBoundary(Root, shell: false);
        await off.CheckAsync(Of("shell", new { command }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.CheckAsync(Of("read_file", new { path = "../B3/settings.txt" })));
    }

    [LinuxTheory]
    [InlineData("..")]
    [InlineData("../B3/settings.txt")]
    [InlineData("conf/../../B3")]
    [InlineData("/")]
    [InlineData("/home")]
    [InlineData("../b4/x")]
    public void A_linux_path_that_resolves_elsewhere_is_OUTSIDE(string path) => Assert.False(Boundary.Inside(path));

    [LinuxFact]
    public void A_symlink_inside_the_folder_is_judged_by_WHERE_IT_LANDS()
    {
        var top = Directory.CreateTempSubdirectory("gatto-scratch-link-").FullName;
        try
        {
            var scratch = Directory.CreateDirectory(Path.Combine(top, "scratch")).FullName;
            Directory.CreateDirectory(Path.Combine(scratch, "real"));
            Directory.CreateSymbolicLink(Path.Combine(scratch, "out"), Directory.CreateDirectory(Path.Combine(top, "away")).FullName);
            Directory.CreateSymbolicLink(Path.Combine(scratch, "stay"), "real");
            var boundary = new ScratchBoundary(scratch);
            Assert.False(boundary.Inside("out/notes.txt"));
            Assert.False(boundary.Inside(Path.Combine(scratch, "out")));
            Assert.True(boundary.Inside("stay/notes.txt"));
            Assert.True(new ScratchBoundary(Path.Combine(scratch, "stay")).Inside(Path.Combine(scratch, "real", "notes.txt")));
        }
        finally { Directory.Delete(top, true); }
    }

    [Fact]
    public void A_command_that_spells_the_folder_in_full_stays_and_one_naming_its_parent_leaves()
    {
        //a model learns the folder from the shell and may use the whole path from then on
        Assert.False(Boundary.Leaves($"Get-Content '{Path.Combine(Root, "conf", "config.txt")}'"));
        Assert.False(Boundary.Leaves($"Get-ChildItem {Root.Replace('\\', '/')} -Recurse"));
        Assert.True(Boundary.Leaves($"Get-ChildItem '{Path.GetDirectoryName(Root)}'"));
    }

    //a task whose shell the sandbox holds can divide and can split on a slash
    [WindowsFact]
    public async Task WITH_THE_SHELL_OFF_ONLY_A_FILE_TOOL_IS_HELD()
    {
        static HookPayload Of(string tool, object arguments) => new(Call: new ToolCall("c1", tool, JsonSerializer.Serialize(arguments)));
        var command = Of("shell", new { command = "dir C:\\" });
        var file = Of("read_file", new { path = "..\\B3\\settings.txt" });
        await new ScratchBoundary(Root, shell: false).CheckAsync(command);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScratchBoundary(Root, shell: false).CheckAsync(file));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary.CheckAsync(command));
    }

    //the folder is compared by whole segments, so a sibling whose name only begins with the folder's is outside
    [Fact]
    public void A_sibling_folder_with_a_longer_name_LEAVES()
    {
        Assert.True(Boundary.Leaves($"Get-ChildItem '{Root}5'"));
        Assert.True(Boundary.Leaves($"Get-Content {Root}-old\\config.txt"));
    }
}
