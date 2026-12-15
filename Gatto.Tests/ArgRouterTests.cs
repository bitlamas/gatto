using Gatto.Cli;

namespace Gatto.Tests;

public class ArgRouterTests
{
    [Fact]
    public void BARE_GATTO_LEAVES_THE_ROLE_FOR_GATTO_JSON()
    {
        var p = ArgRouter.Parse(Array.Empty<string>());
        Assert.Equal("launch", p.Command);
        Assert.Null(p.Role);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--version")]
    public void HELP_AND_VERSION_RETURN_A_NULL_ROLE(string flag)
    {
        Assert.Null(ArgRouter.Parse(new[] { flag }).Role);
    }

    [Fact]
    public void Mode_model_prompt_continue_parse()
    {
        var p = ArgRouter.Parse(new[] { "coder", "-m", "qwen3.6-35b", "-p", "fix it", "--continue" });
        Assert.Equal("coder", p.Role);
        Assert.Equal("qwen3.6-35b", p.Model);
        Assert.Equal("fix it", p.Prompt);
        Assert.True(p.Continue);
    }

    [Fact]
    public void Serve_start_is_foreground_by_default_and_detach_is_opt_in()
    {
        Assert.False(ArgRouter.Parse(new[] { "serve", "start", "deepseek-v4-flash" }).Detach);
        Assert.True(ArgRouter.Parse(new[] { "serve", "start", "deepseek-v4-flash", "--detach" }).Detach);
        Assert.True(ArgRouter.Parse(new[] { "serve", "start", "deepseek-v4-flash", "-d" }).Detach);

        //don't read --detach as the model target
        var p = ArgRouter.Parse(new[] { "serve", "start", "deepseek-v4-flash", "--detach" });
        Assert.Equal("start", p.Subcommand);
        Assert.Equal("deepseek-v4-flash", p.Target);
    }

    [Fact]
    public void Reserved_commands_route()
    {
        Assert.Equal("serve", ArgRouter.Parse(new[] { "serve", "start" }).Command);
        Assert.Equal("doctor", ArgRouter.Parse(new[] { "doctor" }).Command);
    }

    //the command checks its own words, so every word after it reaches Rest in order and none throws here, where the whole help would print
    [Theory]
    [InlineData("")]
    [InlineData("list")]
    [InlineData("--foo")]
    [InlineData("add gatto cards")]
    [InlineData("remove --yes cards extra")]
    public void EXTENSIONS_IS_RESERVED_AND_CARRIES_EVERY_WORD_IN_REST(string typed)
    {
        var words = typed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var p = ArgRouter.Parse(["extensions", .. words]);
        Assert.Equal("extensions", p.Command);
        Assert.Null(p.Role);
        Assert.Equal(words, p.Rest);
    }

    [Fact]
    public void EXTENSIONS_HELP_IS_HELP() => Assert.Equal("help", ArgRouter.Parse(["extensions", "--help"]).Command);

    //the hook is what the other harness runs and open and off are what its skill runs, so the three subcommands parse and a bare inbox is a usage error
    [Theory]
    [InlineData("hook")]
    [InlineData("open")]
    [InlineData("off")]
    public void Inbox_takes_exactly_its_three_subcommands(string sub)
    {
        var p = ArgRouter.Parse(["inbox", sub]);
        Assert.Equal("inbox", p.Command);
        Assert.Equal(sub, p.Subcommand);
    }

    [Fact]
    public void INBOX_OPEN_TAKES_THE_MODEL_ID_AFTER_ITS_FLAG()
    {
        var p = ArgRouter.Parse(["inbox", "open", "--model", "claude-tail-5-5[1m]"]);
        Assert.Equal("open", p.Subcommand);
        Assert.Equal("claude-tail-5-5[1m]", p.Model);
        Assert.Null(p.Target);
        Assert.Null(ArgRouter.Parse(["inbox", "open"]).Model);
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["inbox", "open", "--model"]));
        Assert.Equal("missing value for --model", ex.Message);
    }

    [Fact]
    public void A_BARE_INBOX_IS_A_USAGE_ERROR()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["inbox"]));
        Assert.Equal("gatto inbox needs a subcommand. Valid: hook, open, off", ex.Message);
    }

    [Fact]
    public void AN_UNKNOWN_INBOX_SUBCOMMAND_IS_A_USAGE_ERROR()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["inbox", "wobble"]));
        Assert.Equal("unknown inbox subcommand 'wobble'. Valid: hook, open, off", ex.Message);
    }

    //the probe spawns gatto with this word, so it must stay reserved (a role file named after it would hijack that launch)
    [Fact]
    public void The_probe_word_is_reserved_and_never_a_role_name()
    {
        var a = ArgRouter.Parse(new[] { Gatto.Core.Hardware.HardwareProbe.ChildWord });
        Assert.Equal(Gatto.Core.Hardware.HardwareProbe.ChildWord, a.Command);
        Assert.Null(a.Role);
    }

    //roles are user-editable files, so a bare unknown token parses as a role name rather than a usage error
    [Fact]
    public void Bare_unknown_token_becomes_role_name()
    {
        var p = ArgRouter.Parse(new[] { "frobnicate" });
        Assert.Equal("launch", p.Command);
        Assert.Equal("frobnicate", p.Role);
    }

    [Fact]
    public void Yes_flag_parses()
    {
        var p = ArgRouter.Parse(new[] { "coder", "--yes", "-p", "go" });
        Assert.True(p.Yes);
        Assert.Equal("go", p.Prompt);
    }

    [Fact]
    public void Yes_defaults_false()
    {
        var p = ArgRouter.Parse(new[] { "coder", "-p", "go" });
        Assert.False(p.Yes);
    }

    [Fact]
    public void AUTO_IS_AN_UNKNOWN_OPTION()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(new[] { "--auto" }));
        Assert.Equal("unknown option: --auto", ex.Message);
    }

    [Theory]
    [InlineData(new[] { "-p" }, "missing value")]
    [InlineData(new[] { "coder", "--wat" }, "unknown option")]
    public void Bad_input_throws(string[] argv, string expect)
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(argv));
        Assert.Contains(expect, ex.Message);
    }

    //the prompt flag takes the prompt right after it, so an option there is a usage error rather than a prompt, and the real prompt never reads as an option
    [Theory]
    [InlineData("-p")]
    [InlineData("--prompt")]
    public void A_prompt_flag_followed_by_an_option_is_a_usage_error(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse([flag, "--yes", "list the files"]));
        Assert.Contains($"{flag} needs the prompt right after it", ex.Message);
        Assert.Contains($"{flag}=", ex.Message);
    }

    //the joined form carries a prompt that starts with two dashes, and the rest of the line still parses
    [Theory]
    [InlineData("-p=--dry-run explained", "--dry-run explained")]
    [InlineData("--prompt=--dry-run explained", "--dry-run explained")]
    [InlineData("-p=plain words", "plain words")]
    public void The_joined_form_passes_any_prompt(string arg, string expected)
    {
        var p = ArgRouter.Parse([arg, "--yes"]);

        Assert.Equal(expected, p.Prompt);
        Assert.True(p.Yes);
    }

    [Fact]
    public void Serve_start_with_model_target_parses_subcommand_and_target()
    {
        var p = ArgRouter.Parse(new[] { "serve", "start", "qwen3.6-35b" });
        Assert.Equal("serve", p.Command);
        Assert.Equal("start", p.Subcommand);
        Assert.Equal("qwen3.6-35b", p.Target);
    }

    [Fact]
    public void Serve_stop_has_subcommand_and_no_target()
    {
        var p = ArgRouter.Parse(new[] { "serve", "stop" });
        Assert.Equal("stop", p.Subcommand);
        Assert.Null(p.Target);
    }

    [Fact]
    public void Serve_stop_names_one_model()
    {
        var p = ArgRouter.Parse(new[] { "serve", "stop", "a" });
        Assert.Equal("a", p.Target);
        Assert.False(p.All);
    }

    [Fact]
    public void Serve_stop_all_stops_every_server()
    {
        var p = ArgRouter.Parse(new[] { "serve", "stop", "--all" });
        Assert.True(p.All);
        Assert.Null(p.Target);
    }

    //every word after the verb is read, so a stop that names more than it acts on is refused before anything stops
    [Theory]
    [InlineData("stop", "--all", "a")]
    [InlineData("stop", "a", "--all")]
    [InlineData("stop", "a", "b")]
    [InlineData("start", "--all")]
    [InlineData("status", "--all")]
    [InlineData("stop", "a", "--every")]
    public void Serve_words_that_disagree_are_a_usage_error(params string[] words)
    {
        Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["serve", .. words]));
    }

    [Fact]
    public void Serve_status_parses()
    {
        var p = ArgRouter.Parse(new[] { "serve", "status" });
        Assert.Equal("status", p.Subcommand);
    }

    [Fact]
    public void Serve_with_no_subcommand_defaults_to_status()
    {
        var p = ArgRouter.Parse(new[] { "serve" });
        Assert.Equal("serve", p.Command);
        Assert.Equal("status", p.Subcommand);
        Assert.Null(p.Target);
    }

    [Fact]
    public void Serve_unknown_subcommand_is_a_usage_error_listing_valid_ones()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(new[] { "serve", "frobnicate" }));
        Assert.Contains("frobnicate", ex.Message);
        Assert.Contains("start", ex.Message);
        Assert.Contains("stop", ex.Message);
        Assert.Contains("status", ex.Message);
    }

    [Fact]
    public void Serve_status_json_flag_parses()
    {
        var p = ArgRouter.Parse(new[] { "serve", "status", "--json" });
        Assert.Equal("status", p.Subcommand);
        Assert.True(p.Json);
    }

    [Fact]
    public void Serve_status_json_short_flag_parses()
    {
        Assert.True(ArgRouter.Parse(new[] { "serve", "status", "-j" }).Json);
    }

    [Theory]
    [InlineData("--detach", "--json")]
    [InlineData("-d", "-j")]
    public void Serve_start_detached_takes_json(params string[] flags)
    {
        var p = ArgRouter.Parse(["serve", "start", "a", .. flags]);
        Assert.True(p.Detach);
        Assert.True(p.Json);
    }

    //a foreground start writes the engine's log to the console, so json without detach is refused before anything starts
    [Theory]
    [InlineData("--json")]
    [InlineData("-j")]
    public void Serve_start_json_without_detach_is_a_usage_error(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["serve", "start", "a", flag]));
        Assert.Equal("--json on gatto serve start goes with --detach.", ex.Message);
    }

    [Fact]
    public void Serve_status_bare_leaves_json_false()
    {
        Assert.False(ArgRouter.Parse(new[] { "serve", "status" }).Json);
        Assert.False(ArgRouter.Parse(new[] { "serve" }).Json);
    }

    [Fact]
    public void Parse_ModelNew_WithPath()
    {
        var args = ArgRouter.Parse(["model", "new", @"C:\models\a.gguf"]);
        Assert.Equal("model", args.Command);
        Assert.Equal("new", args.Subcommand);
        Assert.Equal(@"C:\models\a.gguf", args.Target);
    }

    [Fact]
    public void Parse_ModelNew_BareIsAllowed()
    {
        var args = ArgRouter.Parse(["model", "new"]);
        Assert.Equal("new", args.Subcommand);
        Assert.Null(args.Target);
    }

    //the router parses every token after model, and the runner accepts only new alone (which opens the shelf)


    [Fact]
    public void Parse_ModelNew_WithAPath()
    {
        var args = ArgRouter.Parse(["model", "new", @"C:\models\a.gguf", "qwen3.6-27b"]);
        Assert.Equal("model", args.Command);
        Assert.Equal("new", args.Subcommand);
        Assert.Equal(@"C:\models\a.gguf", args.Target);
    }

    [Fact]
    public void Continue_bare_has_null_id()
    {
        var p = ArgRouter.Parse(["--continue"]);
        Assert.True(p.Continue);
        Assert.Null(p.ContinueId);
    }

    [Fact]
    public void Continue_with_id_captures_it()
    {
        var p = ArgRouter.Parse(["--continue", "abc123"]);
        Assert.True(p.Continue);
        Assert.Equal("abc123", p.ContinueId);
    }

    [Fact]
    public void Continue_does_not_swallow_a_following_option_as_the_id()
    {
        var p = ArgRouter.Parse(["--continue", "-p", "hi"]);
        Assert.True(p.Continue);
        Assert.Null(p.ContinueId);
        Assert.Equal("hi", p.Prompt);
    }

    [Fact]
    public void Continue_as_the_last_token_has_null_id()
    {
        var p = ArgRouter.Parse(["-p", "hi", "--continue"]);
        Assert.True(p.Continue);
        Assert.Null(p.ContinueId);
        Assert.Equal("hi", p.Prompt);
    }

    [Fact]
    public void THE_ENDPOINT_FLAG_TAKES_A_NAME_IN_BOTH_FORMS()
    {
        var p = ArgRouter.Parse(["-e", "openrouter", "-m", "nex-agi/nex-n2.5-pro:free", "-p", "hi"]);
        Assert.Equal("openrouter", p.Endpoint);
        Assert.Equal("nex-agi/nex-n2.5-pro:free", p.Model);
        Assert.Equal("hi", p.Prompt);
        Assert.Equal("local", ArgRouter.Parse(["coder", "--endpoint", "local"]).Endpoint);
        Assert.Null(ArgRouter.Parse(["-p", "hi"]).Endpoint);
    }

    //the flag has no bare form, so a missing name is a usage error like -m without a model
    [Theory]
    [InlineData("-e")]
    [InlineData("--endpoint")]
    public void THE_ENDPOINT_FLAG_WITHOUT_A_NAME_IS_A_USAGE_ERROR(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["-p", "hi", flag]));
        Assert.Equal($"missing value for {flag}", ex.Message);
    }

    //the level parses wherever the flag sits on the line, and no flag leaves the role's level in charge
    [Fact]
    public void THE_EFFORT_FLAG_TAKES_A_LEVEL_BEFORE_OR_AFTER_THE_PROMPT()
    {
        Assert.Equal(Gatto.Roles.Models.ThinkingLevel.High, ArgRouter.Parse(["--effort", "high", "-p", "hi"]).Effort);
        Assert.Equal(Gatto.Roles.Models.ThinkingLevel.Max, ArgRouter.Parse(["-e", "openrouter", "-p", "hi", "--effort", "max"]).Effort);
        Assert.Null(ArgRouter.Parse(["-p", "hi"]).Effort);
    }

    [Fact]
    public void THE_EFFORT_FLAG_WITHOUT_A_LEVEL_IS_A_USAGE_ERROR()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["-p", "hi", "--effort"]));
        Assert.Equal("missing value for --effort", ex.Message);
    }

    //a level the thinking map cannot name is refused before anything launches, with the valid names in the message
    [Fact]
    public void AN_UNKNOWN_EFFORT_LEVEL_IS_A_USAGE_ERROR()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["--effort", "extreme", "-p", "hi"]));
        Assert.Contains("invalid thinking level 'extreme'", ex.Message);
    }

    //the REPL already has /effort, so a launch without -p says where the flag works
    [Fact]
    public void THE_EFFORT_FLAG_WITHOUT_A_PROMPT_IS_A_USAGE_ERROR()
    {
        var ex = Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["--effort", "high"]));
        Assert.Equal("--effort works with -p and with gatto audition. in the REPL, /effort sets the level", ex.Message);
    }

    //bare words act and flags modify or inform, so replacing the binary is a bare command
    [Fact]
    public void UPDATE_IS_A_COMMAND_not_a_role()
        => Assert.Equal("update", ArgRouter.Parse(["update"]).Command);

    //the bare command is the only update form, the --update flag must throw
    [Fact]
    public void DASH_DASH_UPDATE_IS_NOT_A_COMMAND()
        => Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["--update"]));

    //a non-reserved bare token becomes a role name, so update must stay in Reserved (a role file named update.json would otherwise launch the REPL)
    [Fact]
    public void UPDATE_CANNOT_BE_SHADOWED_BY_A_ROLE_FILE()
        => Assert.NotEqual("launch", ArgRouter.Parse(["update"]).Command);

    [Theory]
    [InlineData("m")]
    [InlineData("--lite m", true)]
    [InlineData("m --lite", true)]
    [InlineData("--effort high m", false, true)]
    [InlineData("m --effort high", false, true)]
    [InlineData("", false, false, null)]
    [InlineData("--lite", true, false, null)]
    [InlineData("--effort high", false, true, null)]
    public void AUDITION_READS_ITS_FLAGS_ON_BOTH_SIDES_OF_THE_MODEL(string typed, bool lite = false, bool high = false, string? model = "m")
    {
        var p = ArgRouter.Parse(["audition", .. typed.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);
        Assert.Equal(("audition", model, lite, high ? Gatto.Roles.Models.ThinkingLevel.High : null), (p.Command, p.Target, p.Lite, p.Effort));
    }

    [Theory]
    [InlineData("m --effort", "missing value for --effort")]
    [InlineData("--lite m x", "gatto audition takes one model, and 'x' is a second.")]
    [InlineData("m --effort high x", "gatto audition takes one model, and 'x' is a second.")]
    [InlineData("--lite --json", "unknown audition flag '--json'. Valid: --lite, --effort <level>")]
    [InlineData("m --light", "unknown audition flag '--light'. Valid: --lite, --effort <level>")]
    [InlineData("--lite --effort high m", "--lite runs the check at the model's own level, so it takes no --effort.")]
    [InlineData("--effort high m --lite", "--lite runs the check at the model's own level, so it takes no --effort.")]
    public void AUDITION_REFUSES_WHAT_IT_DOES_NOT_READ(string typed, string said) =>
        Assert.Equal(said, Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["audition", .. typed.Split(' ')])).Message);

    [Fact]
    public void AUDITION_REFUSES_A_LEVEL_THAT_IS_NONE() =>
        Assert.Contains("extreme", Assert.Throws<ArgumentException>(() => ArgRouter.Parse(["audition", "m", "--effort", "extreme"])).Message, StringComparison.Ordinal);

    //a help flag after a reserved command prints help, running the command instead costs minutes on audition
    [Theory]
    [InlineData("audition", "--help")]
    [InlineData("audition", "-h")]
    [InlineData("serve", "--help")]
    [InlineData("doctor", "-h")]
    public void A_HELP_FLAG_AFTER_A_RESERVED_COMMAND_IS_HELP(string command, string flag)
        => Assert.Equal("help", ArgRouter.Parse([command, flag]).Command);

    [Fact]
    public void A_HELP_FLAG_AFTER_A_TARGET_IS_STILL_HELP()
        => Assert.Equal("help", ArgRouter.Parse(["audition", "some-model", "--help"]).Command);
}
