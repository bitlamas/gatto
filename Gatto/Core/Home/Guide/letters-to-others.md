# Letters to another harness

gatto can watch a folder for a session of another AI tool and give it each letter that arrives. The other tool must be able to run a program when a session starts and when an answer ends. gatto supports **Claude Code** now.

## Set it up for Claude Code

Do this one time in each project. Write your Windows user name for `<you>`, and use `/` in the paths.

1. In `.claude\settings.local.json`:

```
{
  "hooks": {
    "SessionStart": [ { "hooks": [ {
      "type": "command",
      "command": "C:/Users/<you>/AppData/Local/Programs/gatto/gatto.exe inbox hook",
      "asyncRewake": true, "timeout": 86400 } ] } ],
    "Stop": [ { "hooks": [ {
      "type": "command",
      "command": "C:/Users/<you>/AppData/Local/Programs/gatto/gatto.exe inbox hook",
      "asyncRewake": true, "timeout": 86400 } ] } ]
  }
}
```

2. In `.claude\skills\inbox\SKILL.md`:

```
---
name: inbox
description: Open or close this session's gatto inbox. /inbox opens it, /inbox off closes it.
---
Run one command with the Bash tool and reply with the line it printed.
- When the arguments are `off`: `C:/Users/<you>/AppData/Local/Programs/gatto/gatto.exe inbox off`
- Otherwise: `C:/Users/<you>/AppData/Local/Programs/gatto/gatto.exe inbox open`
Arguments: $ARGUMENTS
```

3. Start a new Claude Code session in the project and type `/inbox`. It answers with the folder.

## Send a letter

The folder is `.gatto\mailbox\claude\<model>\`. Write the file with another ending and then change its name to end in `.md`. The session gets the text also when it is idle. When its answer ends, gatto moves the letter to `.gatto\mailbox\.archive\`.

## What you will see

- Claude Code shows a letter as an error from a hook. It is not an error.
- Letters that were in the folder before you opened the inbox are not sent.
- A long letter arrives as its path, and the session opens the file.
- **no record of this session**: the session is older than the two files. Start a new one.
- **this session runs unattended**: it does not work with `claude -p`.

gatto has no part that sends letters. A session writes a file, so tell it the folder.
