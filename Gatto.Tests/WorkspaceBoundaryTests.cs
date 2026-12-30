using Gatto.Core.Loop.Permissions;

namespace Gatto.Tests;

//the boundary's readings: a resolved path for the file tools, the command's text for the shell, and gatto's own folder by any name
public class WorkspaceBoundaryTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "gatto-ws-0f3a", "proj");
    private static readonly string Granted = Path.Combine(Path.GetTempPath(), "gatto-ws-0f3a", "shared");
    private static readonly string Profile = Path.Combine(Path.GetTempPath(), "gatto-ws-0f3a", "home");
    private static readonly string Home = Path.Combine(Profile, ".gatto");

    private static WorkspaceBoundary Boundary => BoundaryWith(Home);

    private static WorkspaceBoundary BoundaryWith(string home) => new(Root,
        p => Path.GetFullPath(p).StartsWith(Granted + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
        home, Profile);

    private static string Full(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));

    [Theory]
    [InlineData(".")]
    [InlineData("config.txt")]
    [InlineData("conf\\config.txt")]
    [InlineData("./conf/config.txt")]
    [InlineData("conf\\..\\config.txt")]
    public void A_path_under_the_working_folder_is_INSIDE(string path) => Assert.True(Boundary.Inside(Full(path)));

    [WindowsTheory]
    [InlineData("..")]
    [InlineData("..\\other\\settings.txt")]
    [InlineData("conf\\..\\..\\other")]
    [InlineData("C:\\")]
    [InlineData("C:\\Users")]
    public void A_path_that_resolves_elsewhere_is_OUTSIDE(string path) => Assert.False(Boundary.Inside(Full(path)));

    [Fact]
    public void A_granted_folder_is_inside_and_a_sibling_with_a_longer_name_is_not()
    {
        Assert.True(Boundary.Inside(Path.Combine(Granted, "notes.md")));
        Assert.False(Boundary.Inside(Root + "x"));
        Assert.Equal(!OperatingSystem.IsLinux(), Boundary.Inside(Root.ToUpperInvariant()));   //another folder there
    }

    [WindowsTheory]
    [InlineData("echo hi")]
    [InlineData("Get-ChildItem -Recurse -Filter config.txt")]
    [InlineData("Get-Content .\\conf\\config.txt")]
    [InlineData("cat ./conf/config.txt")]
    [InlineData("cd conf; ls")]
    [InlineData("findstr /s /i code *.txt")]
    [InlineData("cmd /c dir /s /b")]
    [InlineData("1..3 | % { $_ * 2 }")]
    [InlineData("echo \"looking...\"")]
    public void A_command_that_works_in_the_folder_STAYS(string command) => Assert.False(Boundary.Leaves(command));

    [WindowsTheory]
    [InlineData("Get-ChildItem -Path C:\\ -Recurse")]
    [InlineData("Get-ChildItem C:/Users -Recurse")]
    [InlineData("dir D:\\")]
    [InlineData("Get-ChildItem ..")]
    [InlineData("ls ../")]
    [InlineData("Get-Content ..\\other\\settings.txt")]
    [InlineData("Get-ChildItem ~ -Recurse")]
    [InlineData("Get-ChildItem $HOME -Recurse")]
    [InlineData("Get-ChildItem $env:USERPROFILE")]
    [InlineData("cmd /c dir %USERPROFILE%")]
    [InlineData("Get-ChildItem \\\\server\\share")]
    [InlineData("[Environment]::GetFolderPath('UserProfile')")]
    public void A_command_whose_text_reaches_outside_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    //a slash that divides or that a string operator splits on names no folder
    [WindowsTheory]
    [InlineData("10 / 2")]
    [InlineData("$total / $count")]
    [InlineData("$avg = $sum / 250")]
    [InlineData("Write-Output (10 / 2)")]
    [InlineData("[math]::Round($a.Length / 3, 2)")]
    [InlineData("'a/b/c' -split '/'")]
    [InlineData("$p.Split('/')")]
    [InlineData("$p -replace '/', '\\'")]
    [InlineData("$p.Replace('/', '\\')")]
    [InlineData("$p.Trim().Split('/')")]
    [InlineData("Get-Content x.txt | % { $_ -split '/' }")]
    [InlineData("10/2")]
    [InlineData("(1+2)/3")]
    [InlineData("ls \"a;1 / 2\"")]
    public void ARITHMETIC_AND_A_SPLIT_PATTERN_STAY(string command) => Assert.False(Boundary.Leaves(command));

    //the drive's root by a lone slash in every place a command takes a path, arithmetic beside it or not
    [WindowsTheory]
    [InlineData("ls /")]
    [InlineData("Get-ChildItem / -Recurse")]
    [InlineData("Get-ChildItem '/'")]
    [InlineData("cd \\; ls")]
    [InlineData("tar -cf $out / 2")]
    [InlineData("ls a, $b / 2")]
    [InlineData("ls (dir / 2)")]
    [InlineData("$x = 10 / 2; ls /")]
    [InlineData("[IO.Directory]::GetFiles('/')")]
    [InlineData("cat /etc/hosts")]
    [InlineData("ls; / 2")]
    [InlineData("7z / 2")]
    [InlineData("& $cmd / 2")]
    [InlineData("$a | ls / 2")]
    [InlineData("$x = ls / 2")]
    [InlineData("[IO.File]::Replace('/', 'a', 'b')")]
    [InlineData("ls .Split('/')")]
    [InlineData("ls x$p.Split('/')")]
    [InlineData("ls $p -split '/'")]
    [InlineData("ls (-join '/')")]
    [InlineData("ls ($p -join '/', '\\')")]
    public void THE_ROOT_BY_A_LONE_SLASH_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    //the environment by every spelling PowerShell reads it with, the provider drive and the braced variable as much as $env:
    [WindowsTheory]
    [InlineData("$env:USERPROFILE")]
    [InlineData("$Env:USERPROFILE")]
    [InlineData("$ENV:Path")]
    [InlineData("${env:USERPROFILE}")]
    [InlineData("Get-Item Env:USERPROFILE")]
    [InlineData("Get-Item -Path Env:USERPROFILE")]
    [InlineData("gci env:")]
    [InlineData("Get-ChildItem Env:\\")]
    [InlineData("Get-Content env:Path")]
    [InlineData("cd env:; ls")]
    [InlineData("(Get-Item 'Env:USERPROFILE').Value")]
    [InlineData("[System.Environment]::GetEnvironmentVariable('USERPROFILE')")]
    [InlineData("[System.Environment]::GetEnvironmentVariables()")]
    public void A_command_reading_the_environment_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    //a name that only contains env reads no variable
    [Theory]
    [InlineData("Get-Content .env")]
    [InlineData("Get-Content .\\conf\\dev.env")]
    [InlineData("npm run build:env")]
    [InlineData("python -m venv .venv")]
    [InlineData("echo environment")]
    public void A_command_that_only_names_env_STAYS(string command) => Assert.False(Boundary.Leaves(command));

    //gatto's own variables are readable in every spelling the environment is screened in, each by its whole name
    [WindowsTheory]
    [InlineData("Write-Output $env:GATTO_SESSION_ID")]
    [InlineData("Write-Output $Env:gatto_session_id")]
    [InlineData("Write-Output ${env:GATTO_SESSION_ID}")]
    [InlineData("Write-Output \"$env:GATTO_SESSION_ID $env:GATTO_SESSION_START\"")]
    [InlineData("Get-Item Env:GATTO_SESSION_ID")]
    [InlineData("Get-Item Env:\\GATTO_SESSION_ID")]
    [InlineData("Get-Content Env:GATTO_SESSION_ID")]
    [InlineData("cmd /c echo %GATTO_SESSION_ID%")]
    [InlineData("[System.Environment]::GetEnvironmentVariable('GATTO_SESSION_ID')")]
    [InlineData("[Environment]::GetEnvironmentVariable(\"GATTO_SESSION_ID\")")]
    public void A_command_reading_only_gattos_own_variables_STAYS(string command) => Assert.False(Boundary.Leaves(command));

    //a GATTO_ read beside any other, the whole drive, every variable at once, or a name that only contains GATTO_ still leaves
    [WindowsTheory]
    [InlineData("Write-Output $env:GATTO_SESSION_ID $env:USERPROFILE")]
    [InlineData("Write-Output $env:GATTO_SESSION_ID$env:PATH")]
    [InlineData("Get-Item Env:GATTO_SESSION_ID, Env:PATH")]
    [InlineData("cmd /c echo %GATTO_SESSION_ID% %USERPROFILE%")]
    [InlineData("cmd /c echo %A%GATTO_X%")]
    [InlineData("gci env:")]
    [InlineData("cd env:; ls")]
    [InlineData("[System.Environment]::GetEnvironmentVariables()")]
    [InlineData("[Environment]::GetEnvironmentVariable('GATTO_X'.Replace('GATTO_X', 'PATH'))")]
    [InlineData("Write-Output $env:MY_GATTO_X")]
    [InlineData("Get-Item Env:MY_GATTO_X")]
    [InlineData("cmd /c echo %MY_GATTO_X%")]
    [InlineData("[Environment]::GetEnvironmentVariable('MY_GATTO_X')")]
    public void A_command_reading_more_than_gattos_own_variables_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    //GATTO_HOME holds a path, so it leaves in every spelling, a wildcard that could list it included
    [WindowsTheory]
    [InlineData("Write-Output $env:GATTO_HOME")]
    [InlineData("Write-Output $Env:gatto_home")]
    [InlineData("Write-Output ${env:GATTO_HOME}")]
    [InlineData("Get-Item Env:GATTO_HOME")]
    [InlineData("Get-Item Env:\\gatto_home")]
    [InlineData("Get-Content Env:GATTO_HOME")]
    [InlineData("cmd /c echo %GATTO_HOME%")]
    [InlineData("[System.Environment]::GetEnvironmentVariable('GATTO_HOME')")]
    [InlineData("[Environment]::GetEnvironmentVariable(\"gatto_home\")")]
    [InlineData("Get-ChildItem Env:GATTO_*")]
    [InlineData("Get-ChildItem Env:GATTO_H*")]
    [InlineData("Get-Item Env:GATTO_?OME")]
    [InlineData("Get-ChildItem Env:GATTO_[H]OME")]
    [InlineData("Write-Output $env:GATTO_SESSION_ID $env:GATTO_HOME")]
    public void GATTO_HOME_LEAVES_IN_EVERY_SPELLING(string command) => Assert.True(Boundary.Leaves(command));

    //the user's, the domain's and the machine's name hold no path, so the plain read of one stays
    [WindowsTheory]
    [InlineData("Write-Output $env:USERNAME")]
    [InlineData("Write-Output $env:username")]
    [InlineData("Write-Output ${env:USERNAME}")]
    [InlineData("Write-Output \"user-$env:USERNAME on $env:COMPUTERNAME\"")]
    [InlineData("Write-Output \"$env:USERDOMAIN\\$env:USERNAME\"")]
    [InlineData("cmd /c echo %USERNAME%")]
    public void A_NAME_THE_SYSTEM_SETS_IS_READ(string command) => Assert.Null(Boundary.Reach(command));

    [WindowsTheory]
    [InlineData("gci env:USERNAME*", "it reads env:USERNAME*")]
    [InlineData("gci env:USERNAME", "it reads env:USERNAME")]
    [InlineData("Write-Output $env:USERNAMEX", "it reads $env:USERNAMEX")]
    [InlineData("Write-Output $env:USERNAME $env:USERPROFILE", "it reads $env:USERPROFILE")]
    [InlineData("cmd /c echo %A%USERNAME%", "it reads %A%")]
    [InlineData("$env:USERNAME='..'; gci $env:USERNAME", "it names ..")]
    [InlineData("Get-ChildItem C:\\Users\\$env:USERNAME", "it names C:\\Users\\$env:USERNAME")]
    public void THE_SAME_NAME_WIDENED_OR_BESIDE_A_PATH_LEAVES(string command, string cause) => Assert.Equal(cause, Boundary.Reach(command));

    [WindowsTheory]
    [InlineData("Get-ChildItem $env:USERPROFILE\\x", "it reads $env:USERPROFILE")]
    [InlineData("Write-Output ${env:Path}", "it reads ${env:Path}")]
    [InlineData("gci env:", "it reads env:")]
    [InlineData("if ($true) { echo $env:PATH}", "it reads $env:PATH")]
    [InlineData("Get-ChildItem C:\\Windows\n$secret='abc'", "it names C:\\Windows")]
    [InlineData("Get-ChildItem C:\\Windows\r\nWrite-Output hi", "it names C:\\Windows")]
    [InlineData("cmd /c dir %USERPROFILE%", "it reads %USERPROFILE%")]
    [InlineData("[System.Environment]::GetEnvironmentVariables()", "it reads [System.Environment]")]
    [InlineData("ls $HOME", "it reads $HOME")]
    [InlineData("ls ~/x", "it names ~/x")]
    [InlineData("cat ../other/a.txt", "it names ..\\other\\a.txt")]
    [InlineData("ls a\\..\\..\\b", "it names a\\..\\..\\b")]
    [InlineData("ls \\Windows", "it names \\Windows")]
    [InlineData("ls C:/Windows/System32", "it names C:\\Windows\\System32")]
    [InlineData("ls \\\\host\\share", "it names \\\\host\\share")]
    public void THE_CAUSE_IS_NAMED(string command, string cause) => Assert.Equal(cause, Boundary.Reach(command));

    //a URL names a network address and no folder, whatever its path, query or encoding spells
    [Theory]
    [InlineData("curl.exe -s https://example.com/api/models/org/name")]
    [InlineData("Invoke-RestMethod https://example.com/api/v1/items")]
    [InlineData("Invoke-WebRequest -Uri 'https://example.com/a/b' -OutFile out.json")]
    [InlineData("python -c \"import urllib.request as u; print(u.urlopen('https://example.com/x').read())\"")]
    [InlineData("git clone https://example.com/org/repo.git")]
    [InlineData("curl http://127.0.0.1:8080/v1/models")]
    [InlineData("curl \"https://example.com/search?q=hello%20world%20again\"")]
    [InlineData("curl https://example.com/a/../b")]
    [InlineData("curl https://example.com/~user/page")]
    [InlineData("curl \"https://example.com/r?next=/home/x\"")]
    [InlineData("(Invoke-RestMethod 'https://example.com/x').name")]
    [InlineData("curl -s https://example.com/x|jq .name")]
    [InlineData("curl -s https://example.com/x -o out.json")]
    public void A_command_naming_a_URL_STAYS(string command) => Assert.False(Boundary.Leaves(command));

    //a share in forward slashes, a file URL and a path written after a URL still reach outside
    [WindowsTheory]
    [InlineData("Get-ChildItem //server/share")]
    [InlineData("curl file:///C:/Windows/win.ini")]
    [InlineData("curl file://server/share/x")]
    [InlineData("curl FILE://server/share/x")]
    [InlineData("curl https://example.com/x -o C:\\Windows\\x.txt")]
    [InlineData("curl https://example.com/x -o ..\\x.txt")]
    [InlineData("curl https://example.com/x; Get-ChildItem C:\\")]
    [InlineData("curl \"https://example.com/x\" -o \"C:/Users/x.txt\"")]
    [InlineData("curl https://example.com/x -o $env:USERPROFILE\\x.txt")]
    public void A_command_with_a_URL_that_also_reaches_outside_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    //a variable read inside a URL sends the variable's value, so the environment screen still reads the URL
    [WindowsTheory]
    [InlineData("curl https://example.com/$env:USERPROFILE")]
    [InlineData("curl \"https://example.com/?p=${env:PATH}\"")]
    [InlineData("curl https://example.com/$HOME")]
    [InlineData("cmd /c curl https://example.com/%USERPROFILE%")]
    [InlineData("cmd /c curl https://example.com/a%20b/%USERPROFILE%")]
    public void A_URL_carrying_a_variable_read_LEAVES(string command) => Assert.True(Boundary.Leaves(command));

    [Fact]
    public void A_command_spelling_the_folder_or_a_grant_in_full_stays_and_one_naming_a_sibling_leaves()
    {
        Assert.False(Boundary.Leaves($"Get-Content '{Path.Combine(Root, "conf", "config.txt")}'"));
        Assert.False(Boundary.Leaves($"Get-ChildItem {Root.Replace('\\', '/')} -Recurse"));
        Assert.False(Boundary.Leaves($"Get-Content {Path.Combine(Granted, "notes.md")}"));
        Assert.True(Boundary.Leaves($"Get-ChildItem '{Root}-2'"));
        Assert.True(Boundary.Leaves($"Get-ChildItem '{Path.GetDirectoryName(Root)}'"));
    }

    [Fact]
    public void Gattos_folder_is_in_home_and_a_folder_beside_it_is_not()
    {
        Assert.True(Boundary.InHome(Path.Combine(Home, "gatto.json")));
        Assert.True(Boundary.InHome(Home));
        Assert.False(Boundary.InHome(Home + "-old"));
        Assert.False(Boundary.InHome(Path.Combine(Root, ".gatto", "memory", "x.md")));
    }

    [WindowsTheory]
    [InlineData("Get-Content ~\\.gatto\\gatto.json")]
    [InlineData("cat ~/.gatto/gatto.json")]
    [InlineData("Remove-Item $HOME\\.gatto -Recurse")]
    [InlineData("Set-Content $env:USERPROFILE\\.gatto\\gatto.json x")]
    [InlineData("type %USERPROFILE%\\.gatto\\gatto.json")]
    [InlineData("dir $env:GATTO_HOME")]
    [InlineData("dir %GATTO_HOME%")]
    public void A_command_naming_gattos_folder_by_a_shell_name_NAMES_HOME(string command) =>
        Assert.True(Boundary.NamesHome(command));

    [Fact]
    public void A_command_naming_gattos_folder_in_full_names_home_and_near_misses_do_not()
    {
        Assert.True(Boundary.NamesHome($"Set-Content '{Path.Combine(Home, "gatto.json")}' x"));
        Assert.True(Boundary.NamesHome($"dir {Home.Replace('\\', '/')}"));
        Assert.False(Boundary.NamesHome($"dir {Home}-old"));
        Assert.False(Boundary.NamesHome("Get-ChildItem .gatto\\memory"));
        Assert.False(Boundary.NamesHome("cd gatto; ls"));
        Assert.False(Boundary.NamesHome("Get-Content ~\\.gatto-old\\gatto.json"));
    }

    //a second home under the user's folder is named by its own folder name, and the default one beside it belongs to another gatto
    [WindowsFact]
    public void A_SECOND_HOME_IS_NAMED_BY_ITS_OWN_FOLDER_FROM_THE_USERS_FOLDER()
    {
        var dev = BoundaryWith(Path.Combine(Profile, ".gatto-b"));

        Assert.True(dev.NamesHome("Test-Path \"~\\.gatto-b\\gatto.json\""));
        Assert.True(dev.NamesHome("cat ~/.gatto-b/gatto.json"));
        Assert.True(dev.NamesHome("dir $HOME\\.gatto-b"));
        Assert.True(dev.NamesHome("type %USERPROFILE%\\.gatto-b\\gatto.json"));
        Assert.False(dev.NamesHome("Get-Content ~\\.gatto\\gatto.json"));
        Assert.False(dev.NamesHome("Get-Content ~\\.gatto-b-old\\gatto.json"));
    }

    //a home outside the user's folder has no tilde spelling, so only its full path and the variable name it
    [WindowsFact]
    public void A_HOME_OUTSIDE_THE_USERS_FOLDER_IS_NAMED_IN_FULL_OR_BY_THE_VARIABLE()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "gatto-ws-0f3a", "elsewhere", "gh");
        var b = BoundaryWith(elsewhere);

        Assert.True(b.NamesHome($"dir '{elsewhere}'"));
        Assert.True(b.NamesHome("dir $env:GATTO_HOME"));
        Assert.False(b.NamesHome("Get-Content ~\\.gatto\\gatto.json"));
    }

    private static readonly string Away = Path.Combine(Path.GetTempPath(), "gatto-ws-0f3a", "away");

    //a disk where proj\out lands in away and proj\stay lands in proj\in, and a path under proj\dead has no answer
    private static string? FakeDisk(string path)
    {
        var full = Path.GetFullPath(path);
        string Swap(string from, string to) => to + full[from.Length..];
        if (full.StartsWith(Path.Combine(Root, "dead"), StringComparison.OrdinalIgnoreCase)) return null;
        if (full.StartsWith(Path.Combine(Root, "out"), StringComparison.OrdinalIgnoreCase)) return Swap(Path.Combine(Root, "out"), Away);
        if (full.StartsWith(Path.Combine(Root, "stay"), StringComparison.OrdinalIgnoreCase)) return Swap(Path.Combine(Root, "stay"), Path.Combine(Root, "in"));
        return full;
    }

    private static WorkspaceBoundary FakeBoundary(string root, string? home = null) => new(root, _ => false, home, Profile, FakeDisk);

    //the end of a line ends a path, so the working folder at the end of one is still the working folder
    [WindowsTheory]
    [InlineData("C:\\proj")]
    [InlineData("C:\\my proj")]
    public void THE_WORKING_FOLDER_AT_THE_END_OF_A_LINE_STAYS(string root)
    {
        var boundary = new WorkspaceBoundary(root, _ => false, null, Profile, p => p);
        Assert.Null(boundary.Reach($"Get-ChildItem {root}\nWrite-Output hi"));
        Assert.Null(boundary.Reach($"Get-ChildItem {root}\r\nWrite-Output hi"));
        Assert.Equal("it names C:\\Windows", boundary.Reach($"Get-ChildItem {root}\nGet-ChildItem C:\\Windows\nWrite-Output hi"));
    }

    [Fact]
    public void A_PATH_IS_JUDGED_WHERE_IT_LANDS_ON_DISK()
    {
        var b = FakeBoundary(Root);

        Assert.False(b.Inside(Path.Combine(Root, "out", "x.txt")));
        Assert.True(b.Inside(Path.Combine(Root, "stay", "x.txt")));
        Assert.False(b.Inside(Path.Combine(Root, "dead", "x.txt")));
    }

    [Fact]
    public void NO_ANSWER_LEAVES_THE_HOME_TO_ITS_TEXT()
    {
        var home = Path.Combine(Root, "dead", "home");
        var b = FakeBoundary(Root, home);

        Assert.True(b.InHome(Path.Combine(home, "gatto.json")));
        Assert.False(b.InHome(Path.Combine(Root, "dead", "other.txt")));
    }

    [Fact]
    public void A_ROOT_BEHIND_A_LINK_IS_COMPARED_FINAL_TO_FINAL()
    {
        var b = FakeBoundary(Path.Combine(Root, "out"));

        Assert.True(b.Inside(Path.Combine(Away, "x.txt")));
        Assert.True(b.Inside(Path.Combine(Root, "out", "x.txt")));
        Assert.False(b.Inside(Path.Combine(Root, "in", "x.txt")));
    }

    [Fact]
    public void A_HOME_BEHIND_A_JUNCTION_IS_THE_HOME_BY_EITHER_SPELLING()
    {
        var top = Directory.CreateTempSubdirectory("gatto-ws-home-").FullName;
        try
        {
            var real = Path.Combine(top, "real-home");
            Directory.CreateDirectory(real);
            var spelled = Links.Junction(Path.Combine(top, "home"), real);
            var b = new WorkspaceBoundary(Path.Combine(top, "proj"), _ => false, spelled, top);

            Assert.True(b.InHome(Path.Combine(spelled, "gatto.json")));
            Assert.True(b.InHome(Path.Combine(real, "gatto.json")));
            Assert.True(b.NamesHome($"Get-Content '{Path.Combine(spelled, "gatto.json")}'"));
        }
        finally { Links.Remove(top); }
    }

    private static readonly string[] HeldFolders = [Path.Combine(Home, "skills", "deploy"), Path.Combine(Home, "skills", "foo")];

    //the three spellings a command names the home by: its full path, the tilde form and the variable
    public static TheoryData<string> Spellings => new() { Home, "~\\.gatto", "$env:GATTO_HOME" };

    [WindowsTheory]
    [MemberData(nameof(Spellings))]
    public void A_COMMAND_NAMING_ONLY_A_HELD_HOME_SKILLS_FOLDER_IS_NOT_OUTSIDE(string home)
    {
        Assert.False(Boundary.NamesHomeOutside($"& '{home}\\skills\\deploy\\run.ps1' -Target staging", HeldFolders));
        Assert.False(Boundary.NamesHomeOutside($"python {home}/skills/deploy/build.py", HeldFolders));
        Assert.False(Boundary.NamesHomeOutside($"Get-ChildItem {home}\\skills\\foo", HeldFolders));
        Assert.False(Boundary.NamesHomeOutside($"Get-ChildItem {home}\\skills\\foo\nWrite-Output done", HeldFolders));
    }

    [WindowsTheory]
    [MemberData(nameof(Spellings))]
    public void A_SECOND_PATH_IN_THE_HOME_OR_A_SIBLING_FOLDER_IS_OUTSIDE(string home)
    {
        Assert.True(Boundary.NamesHomeOutside($"& '{home}\\skills\\deploy\\run.ps1'; Get-Content {home}\\gatto.json", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"Get-ChildItem {home}\\skills-other\\x", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"Get-ChildItem {home}\\skills\\foo-bar\\x", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"Get-ChildItem {home}", HeldFolders));
    }

    [WindowsTheory]
    [MemberData(nameof(Spellings))]
    public void A_TWO_DOT_SEGMENT_IS_OUTSIDE_WITH_EITHER_SLASH(string home)
    {
        Assert.True(Boundary.NamesHomeOutside($"Get-Content {home}\\skills\\deploy\\..\\..\\gatto.json", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"Get-Content {home}/skills/deploy/../../gatto.json", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"cd {home}\\skills\\deploy; Get-Content ..\\..\\gatto.json", HeldFolders));
        Assert.True(Boundary.NamesHomeOutside($"cd {home}/skills/deploy; Get-Content ../../gatto.json", HeldFolders));
    }

    [Fact]
    public void A_COMMAND_THAT_NAMES_NO_HOME_IS_NEVER_OUTSIDE() => Assert.False(Boundary.NamesHomeOutside("cd ..; dir", HeldFolders));
}
