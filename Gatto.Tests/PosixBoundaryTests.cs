using System.Text.Json;
using Gatto.Core.Loop.Permissions;
using Gatto.Core.Tools;

namespace Gatto.Tests;

//the permission readings on a Linux disk and over bash, where the older tests speak of drives and PowerShell
public sealed class PosixBoundaryTests : IDisposable
{
    //where the tests run the fact does nothing on Windows, whose own tests cover it
    private static bool Skip => !OperatingSystem.IsLinux();

    private readonly string _base = Directory.CreateTempSubdirectory("gatto-posix-").FullName;
    private string Proj => Folder("proj");
    private string Outside => Folder("outside");
    private string Profile => Folder("user");
    private string Home => Folder("user", ".gatto");

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private string Folder(params string[] names) => Directory.CreateDirectory(Path.Combine([_base, .. names])).FullName;

    private WorkspaceBoundary Boundary(string? granted = null) =>
        new(Proj, p => granted is not null && (p + "/").StartsWith(granted + "/", StringComparison.Ordinal), Home, Profile);

    [Fact]
    public void A_LINK_OUT_OF_THE_FOLDER_IS_OUTSIDE_BY_EVERY_ROAD()
    {
        if (Skip) return;
        File.WriteAllText(Path.Combine(Outside, "x.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(Proj, "d"), Outside);
        Directory.CreateSymbolicLink(Path.Combine(Proj, "up"), "../outside");
        File.CreateSymbolicLink(Path.Combine(Proj, "f"), Path.Combine(Outside, "x.txt"));
        Directory.CreateSymbolicLink(Path.Combine(Proj, "chain"), "d");

        foreach (var road in new[] { "d/x.txt", "d/new/deep.txt", "up/x.txt", "f", "chain/x.txt" })
            Assert.False(Boundary().Inside(Path.Combine(Proj, road)), road);
        Assert.Equal(Path.Combine(Outside, "new", "deep.txt"), FinalPath.OnDisk(Path.Combine(Proj, "chain", "new", "deep.txt")));
    }

    [Fact]
    public void A_LINK_THAT_STAYS_IN_THE_FOLDER_IS_INSIDE_AND_SO_IS_A_FILE_NOT_WRITTEN_YET()
    {
        if (Skip) return;
        Folder("proj", "a", "b");
        Directory.CreateSymbolicLink(Path.Combine(Proj, "a", "back"), "../a/b");
        Assert.Equal(Path.Combine(Proj, "a", "b", "n.txt"), FinalPath.OnDisk(Path.Combine(Proj, "a", "back", "n.txt")));
        Assert.True(Boundary().Inside(Path.Combine(Proj, "a", "back", "n.txt")));
        Assert.True(Boundary().Inside(Path.Combine(Proj, "not", "yet.txt")));
        Assert.False(FinalPath.Unopened(Path.Combine(Proj, "not", "yet.txt")));
    }

    [Fact]
    public void A_DEAD_LINK_AND_A_LOOP_ANSWER_NOTHING_AND_ARE_UNOPENED()
    {
        if (Skip) return;
        File.CreateSymbolicLink(Path.Combine(Proj, "dead"), Path.Combine(Outside, "later.txt"));
        File.CreateSymbolicLink(Path.Combine(Proj, "one"), "two");
        File.CreateSymbolicLink(Path.Combine(Proj, "two"), "one");
        foreach (var name in new[] { "dead", "dead/x", "one" })
        {
            Assert.Null(FinalPath.OnDisk(Path.Combine(Proj, name)));
            Assert.True(FinalPath.Unopened(Path.Combine(Proj, name)), name);
        }
    }

    [Fact]
    public void A_LINK_TO_GATTOS_FOLDER_IS_GATTOS_FOLDER()
    {
        if (Skip) return;
        Directory.CreateSymbolicLink(Path.Combine(Proj, "cfg"), Home);
        Assert.True(Boundary().InHome(Path.Combine(Proj, "cfg", "gatto.json")));
    }

    [Fact]
    public void A_FOLDER_WHOSE_NAME_DIFFERS_ONLY_BY_CASE_IS_ANOTHER_FOLDER()
    {
        if (Skip) return;
        Assert.False(Boundary().Inside(Path.Combine(_base, "PROJ", "x.txt")));
        var store = PermissionStore.InMemory(Proj);
        store.GrantWriteDir(Outside, persist: false);
        Assert.True(store.AllowsWrite(Path.Combine(Outside, "x")));
        Assert.False(store.AllowsWrite(Path.Combine(_base, "OUTSIDE", "x")));
        store.GrantShellPrefix("git status", persist: false);
        Assert.True(store.AllowsShell("git status -s"));
        Assert.False(store.AllowsShell("GIT status"));
    }

    [Theory]
    [InlineData("ls -la src")]
    [InlineData("grep -rn 'todo' . | head -5")]
    [InlineData("cat a/b.txt > out/c.txt 2>/dev/null")]
    [InlineData("sed -i 's/a/b/g' x.txt")]
    [InlineData("for f in *.txt; do wc -l \"$f\"; done")]
    [InlineData("N=3; echo $N $((N / 2)) $PWD")]
    [InlineData("for F in *.c; do echo $F; done")]
    [InlineData("curl -s https://example.com/a/b")]
    [InlineData("echo $GATTO_SESSION_ID")]
    [InlineData("cd src && make")]
    [InlineData("cat env cd")]
    [InlineData("git diff HEAD~1 -- a..b")]
    [InlineData("cat PROJ/x.txt")]
    [InlineData("cd PROJ")]
    public void A_COMMAND_THAT_WORKS_IN_THE_FOLDER_STAYS(string command)
    {
        if (Skip) return;
        Assert.False(Boundary().Leaves(command.Replace("PROJ", Proj)));
    }

    [Theory]
    [InlineData("cat /etc/passwd")]
    [InlineData("cat</etc/passwd")]
    [InlineData("echo x >/tmp/y")]
    [InlineData("ls /")]
    [InlineData("gcc -I/usr/include a.c")]
    [InlineData("dd if=/dev/sda")]
    [InlineData("cat {/etc/passwd,x}")]
    [InlineData("cat \\/etc/passwd")]
    [InlineData("cat file:///etc/passwd")]
    [InlineData("cat ../x")]
    [InlineData("cat a/../../x")]
    [InlineData("cat \"..\"/x")]
    [InlineData("ls ~")]
    [InlineData("ls ~root/x")]
    [InlineData("cat $HOME/x")]
    [InlineData("cat \"${HOME}/x\"")]
    [InlineData("HOME=x; cat $HOME/y")]
    [InlineData("cd; ls")]
    [InlineData("cd - && ls")]
    [InlineData("cd && ls")]
    [InlineData("env | grep KEY")]
    [InlineData("true && printenv")]
    [InlineData("echo $OPENAI_API_KEY")]
    [InlineData("cat $GATTO_HOME/gatto.json")]
    [InlineData("cat PROJ2/x.txt")]
    [InlineData("curl https://example.com/$SECRET_KEY")]
    [InlineData("cat $((1+1))/../../x")]
    public void A_COMMAND_WHOSE_TEXT_REACHES_OUTSIDE_LEAVES(string command)
    {
        if (Skip) return;
        Assert.True(Boundary().Leaves(command.Replace("PROJ", Proj)));
    }

    [Theory]
    [InlineData("cat HOMEDIR/gatto.json")]
    [InlineData("cat ~/.gatto/gatto.json")]
    [InlineData("cat ~/'.gatto'/gatto.json")]
    [InlineData("cat \"$HOME\"/.gatto/gatto.json")]
    [InlineData("cat ${HOME}//.gatto/./gatto.json")]
    [InlineData("rm -rf ~/.gatto")]
    [InlineData("ls $GATTO_HOME")]
    [InlineData("ls \"${GATTO_HOME}/permissions\"")]
    [InlineData("cat ~/.gatto/sessions/../gatto.json")]
    [InlineData("cat ~/.gatto/{sessions,gatto.json}")]
    public void A_COMMAND_NAMING_GATTOS_FOLDER_IS_ASKED_EVEN_IN_WILD_MODE(string command)
    {
        if (Skip) return;
        command = command.Replace("HOMEDIR", Home);
        Assert.True(Boundary().NamesHome(command));
        Assert.True(Boundary().NamesHomeOutside(command, [], PermissionGate.WildOpenPlaces));
    }

    [Theory]
    [InlineData("ls ~/.gatto-b")]
    [InlineData("ls .gatto/mailbox")]
    [InlineData("echo gatto")]
    public void A_COMMAND_THAT_NAMES_ANOTHER_FOLDER_DOES_NOT(string command)
    {
        if (Skip) return;
        Assert.False(Boundary().NamesHome(command));
    }

    [Fact]
    public void AN_OPEN_PLACE_OF_GATTOS_FOLDER_RUNS_UNASKED_AND_A_LONGER_NAME_DOES_NOT()
    {
        if (Skip) return;
        Assert.False(Boundary().NamesHomeOutside("cat ~/.gatto/sessions/a.jsonl", [], PermissionGate.WildOpenPlaces));
        Assert.True(Boundary().NamesHomeOutside("cat ~/.gatto/sessions-old/a", [], PermissionGate.WildOpenPlaces));
    }

    private async Task<ToolResult> Run(object args) =>
        await new ShellTool().ExecuteAsync(JsonSerializer.SerializeToElement(args), new TestToolContext(Proj), default);

    [Fact]
    public async Task THE_SHELL_IS_BASH_IN_THE_FOLDER_WITH_UTF8_AND_NO_WAIT_FOR_INPUT()
    {
        if (Skip) return;
        Assert.Contains("bash", new ShellTool().Description, StringComparison.Ordinal);
        var r = await Run(new { command = "[[ -n $BASH_VERSION ]] && pwd; cat; echo 'ção 猫'; echo bad >&2; exit 3" });
        Assert.True(r.IsError);
        Assert.Contains(Proj, r.Text, StringComparison.Ordinal);
        Assert.Contains("ção 猫", r.Text, StringComparison.Ordinal);
        Assert.Contains("bad", r.Text, StringComparison.Ordinal);
        Assert.Contains("exit code 3", r.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_TIMEOUT_KILLS_THE_WHOLE_TREE_AND_KEEPS_THE_OUTPUT()
    {
        if (Skip) return;
        var r = await Run(new { command = "echo early; (sleep 30; touch late) & sleep 30", timeout_ms = 600 });
        Assert.True(r.IsError);
        Assert.Contains("timed out", r.Text, StringComparison.Ordinal);
        Assert.Contains("early", r.Text, StringComparison.Ordinal);
    }
}
