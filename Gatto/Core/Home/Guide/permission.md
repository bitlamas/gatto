# Permission

gatto asks before the model writes a file, runs a command or uses the web. To take back a yes, type `/permissions` to see the list, and then `/permissions revoke <n>`.

## What asks and what does not

- No question: read a file, find files, search in files, search the memory and write to it, ask you something, give a job to a role that only reads (subagents.md).
- A question: `write_file`, `edit_file`, `shell`, `web_search`, `web_fetch`, `run_agent` with any other role, and the tools of the extensions you add.

## The answers

- **Yes**: this one time.
- **Yes, always allow … on this project**: gatto shows what this allows. For a file, this is a folder with all that is in it. For a command, it is the first two words, for example `git status`. For another tool, it is the tool.
- **No**: the model reads that you refused, and continues.
- `Esc`: refuse and stop the answer.

To tell the model why after a **No**, set `deny_reason` to `true` in `gatto.json`.

## Why it asks again for a command you allowed

A command that contains `;`, `|`, `&`, `>`, `<`, `$(`, ``` or a new line asks each time, because a second command can be in it. A command with an option as its second word, such as `git -C`, also asks each time.

## Where the answers are kept

In `~\.gatto\permissions\`, one file for each project folder. What you allow in one project is not allowed in another. A project cannot bring its own permissions.

## Folders that always ask

gatto asks for each write to its own folder, `~\.gatto\`, or to `~\.claude\skills\`, and for each command that names `~\.gatto\`. These questions have no **always**. Wild mode asks some of them too (wild-mode.md).

To stop the questions for a time, see wild mode (wild-mode.md). In a script nobody can answer, see use gatto in a script (scripts.md).
