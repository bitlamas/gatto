# Wild mode

Press `Shift+Tab` or type `/wild`. gatto then runs commands and writes files with no question, until you turn it off or leave.

⚠ In wild mode the model can delete files and run any command that you can run. Use it in a folder that is in git, and look at what it does. The sandbox (sandbox.md) limits where a command can write.

## Turn it off

- `Shift+Tab` again, or `/safe`: off for this session
- `/wild never`: off, also for this project's next sessions, if `wild` is not `true` in `gatto.json`

## Keep it on

- For one project: `/wild always`.
- For every project: `wild` set to `true` in `gatto.json`.

## Never allow it in a project

Write this in the project's `.gatto.json`. It is also valid for the folders below it.

```
{ "wild": false }
```

A project cannot turn wild mode on. gatto ignores `true` in that file.

## What still asks

- a write to `~\.gatto\`, except to its `mailbox\`
- a command that names `~\.gatto\`, except its records, such as `sessions\` and `cache\`, and the folders of your skills
- a write to `~\.claude\skills\`
