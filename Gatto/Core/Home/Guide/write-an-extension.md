# Write an extension

In this file: Where the file is; A tool; What a script can use; A slash command; A hook; A rule for the model; Notes for the model; An endpoint; If it does not work; Share it.

An extension is one C# script file, `<name>.csx`, in `~\.gatto\extensions\`. It gives gatto a new tool, a hook, a slash command or an endpoint. There is no build step.

1. Write the file. Start from the example on this page. The tool `write_file` makes the folder too, if it is not there.
2. Run `gatto doctor`. It compiles each script, runs none of them, and shows the file and the line of an error.
3. Start gatto again. It loads scripts only when it starts, and it asks before it loads a script that is new or changed. Answer **Yes, load it**.
4. Ask gatto for something that needs the tool. `/tools` shows if the tool is there.

gatto can write the file for you. It cannot use or test the new tool in the same session, so the work is not finished before step 4. ⚠ The script's own code runs with your rights as soon as gatto loads it, so read it before you say yes.

## Where the file is

```
~\.gatto\extensions\my_tool.csx
~\.gatto\extensions\my_tool\main.csx     a folder, if you need more than one file
```

gatto never loads an extension from a project. This page is for version 11 of the host API, the one in gatto 0.5.16.

## A tool

This example reads a web page. Save it as `page_text.csx`.

```
// page_text.csx: read a web page and return its text
using System.Text.RegularExpressions;

Gatto.Register(
    "page_text",
    "Fetch a web page and return its visible text. Use when the user gives a URL.",
    """{"type":"object","properties":{"url":{"type":"string"}},"required":["url"]}""",
    async (args, ctx, ct) =>
    {
        var url = args.GetProperty("url").GetString() ?? "";
        if (url.Length == 0) throw new Exception("url must not be empty");

        var page = await Gatto.Http.FetchAsync(url, ct);
        var text = Regex.Replace(page.Text, "<script.*?</script>|<style.*?</style>|<[^>]+>", " ",
                                 RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(System.Net.WebUtility.HtmlDecode(text), @"\s+", " ").Trim();
        if (text.Length > 20000) text = text[..20000] + " ... [cut]";

        return new ToolResult(text, Gloss: $"{text.Length} characters");
    });
```

`Gatto.Register` takes four things:

- **the name**: lowercase letters, digits and `_`. If another tool has the name, gatto does not load the script.
- **the description**: the model reads this to decide when to use the tool. Say what it does and when to use it.
- **the arguments**: a JSON Schema object, as text.
- **the code**: it gets the arguments, a context and a cancellation token. `ctx.Cwd` is the folder of the session.

### What it returns

```
new ToolResult(string Text, bool IsError = false, string? Gloss = null)
```

- **Text** is what the model reads. Give it a limit, because it uses the context.
- **Gloss** is the short line that a person sees.
- For an error, throw an exception. The model gets its message.

gatto asks the user before each call of your tool, as for a command (permission.md).

## What a script can use

- `Gatto.Http.FetchAsync(url, ct)`: read a web address. It is an error after 30 seconds or above 2 MB, and for an address of this PC or of your own network. The result has `Text`, `ContentType` and `FinalUrl`.
- `Settings.Get<string>("key")` and `Settings.Set("key", value)`: the script's own settings, in `~\.gatto\extensions\<name>.json`.
- `Secrets.Get("key")` and `Secrets.Set("key", "value")`: the same for a password or a key, encrypted in `~\.gatto\secrets\`.
- `Gatto.Home` and `Gatto.Cwd`: gatto's folder and the folder of the session.
- `Gatto.Ui.CanAsk`: false when nobody can answer a question, as with `gatto -p`.
- `Gatto.Session`: the `Id`, `Start` and `Seat` (`gatto/<model>/<role>`) of the session, in a command or a hook, not while the script loads.
- `Gatto.Log("text")`: show a line to the user.

If you make your own `HttpClient`, set its `Timeout`. Without it, .NET stops the request after 100 seconds.

## A slash command

```
Gatto.Command("/hello", "[name]", "say hello", (arg, ct) =>
    Task.FromResult(arg.Length == 0 ? "hello" : $"hello, {arg}"));
```

The four parts are the name, the arguments as the menu shows them, a short description, and the code. The text it returns goes on the screen, and the model does not see it. A name that gatto or another script has is refused.

## A hook

A hook runs when something happens in a session. This one stops a command:

```
Gatto.On("tool_call", payload =>
{
    if (payload.Call?.Name == "shell" && payload.Call.ArgumentsJson.Contains("git push"))
        throw new Exception("pushing is for the user");
    return Task.CompletedTask;
});
```

- `tool_call`: before a tool runs. If your code throws, the tool does not run, and the model gets the message.
- `tool_result`: after a tool ran. It can read the result and not change it.
- `message_end`: after an answer.
- `session_summary`: after `/compact` writes a summary.

In the last three, an error in your code does not stop the session. The first two also run for a subagent (subagents.md).

## A rule for the model

```
Gatto.Policy("When the user gives a URL, read it with page_text before you answer.");
```

This puts one line in the instructions of each session, at most 200 characters, one for each script. Use it only if the model does not use the tool when it must. `/tools` shows the line.

## Notes for the model

```
using System.IO;

var notes = Path.Combine(Gatto.Home, "notes.md");
Gatto.Context(request => File.Exists(notes) ? File.ReadAllText(notes) : null);
```

Each script can put one text, cut at 4,000 characters, in the instructions of a session. gatto runs the code when a session starts, at `/new`, `/role`, `/model` and each compaction. It waits for the code, so read only files of this PC. `request` has `Cwd` and `Session`. `/context` shows each script's size.

## An endpoint

If a service speaks the OpenAI protocol and takes a key, you need no script: see other servers (other-servers.md). A script is for a service that needs its own headers, a login or a usage limit on the screen.

```
// my_cloud.csx: an endpoint, used with gatto -e my_cloud
Gatto.Endpoint(
    "my_cloud",
    "https://api.example.com",
    context: 200000,
    models: new[] { "big-model", "small-model" },
    headers: async ct => new Dictionary<string, string>
    {
        ["Authorization"] = "Bearer " + Environment.GetEnvironmentVariable("MY_CLOUD_KEY"),
    },
    quota: usage => usage.TryGetProperty("requests_left", out var left)
        ? new Allowance("requests", AllowanceShape.Remaining, Remaining: left.GetInt64())
        : null);
```

- **the address**: https, or http on this PC. Do not write `/v1`, gatto adds it.
- **context**: how many tokens a conversation can use.
- **models**: what `/model` lists. The first is the default.
- **headers**: runs before each request. Do not write a key in the file.
- **quota**: reads the usage in each answer. The last line of the screen shows what it returns: what is left, what is used, or a percentage.
- **thinking**: a JSON object with one part of a request for each effort level.

Only the name and the address are necessary. For a login, read grok.csx and openai.csx (https://github.com/bitlamas/gatti-extensions).

## If it does not work

- **gatto shows an error when it starts**: the script did not compile, or a tool or an endpoint has a name that is already used. gatto continues without the script. If only the name of a slash command is used, gatto leaves out that command.
- **The model never uses the tool**: change the description. Say when to use it.
- **The change has no effect**: start gatto again.

## Share it

To put it on the extensions page (https://gatto.computer/extensions/), open a pull request on gatto-extensions (https://github.com/bitlamas/gatto-extensions). A person reads each line before it goes there.

You can also make a GitHub repository of your own. Put the `.csx` files and an `index.json` at its root:

```
{
  "format": 1,
  "extensions": [
    {
      "name": "my_tool",
      "description": "what it does, in one line",
      "licence": "MIT",
      "api": 10,
      "sha256": "<64 hex characters>"
    }
  ]
}
```

- **name**: lowercase letters, digits and `_`, at most 64 characters. The file is `<name>.csx`.
- **api**: the version of the host API that the script needs.
- **sha256**: of the file that GitHub gives out. gatto checks it at each install and update. Compute it from the committed file, and add the line `*.csx text eol=lf` to `.gitattributes`. If not, Windows can change the line ends and the check fails.
- The list can have at most 500 entries.

People add it with `gatto extensions repo add <owner>/<repo>` (extension-repositories.md). After a push, wait about five minutes, because GitHub can give out the old file with the new list.
