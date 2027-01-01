# Wild mode

⚠ In wild mode the model can delete files and run any command that you can run, with no question. Use it in a folder that is in git, and look at what it does. The sandbox (sandbox.md) limits where a command can write.

To turn it on, press `Shift+Tab` or type `/wild`. It stays on until you turn it off or leave.

## Turn it off

- `Shift+Tab` again, or `/safe`: off for this session
- `/wild never`: off, also for this project's next sessions

## Keep it on

- For one project: `/wild always`.
- For every project: `wild` set to `true` in `gatto.json`. A project where you typed `/wild never` stays off.

## Never allow it in a project

Write this in the project's `.gatto\config.json`. It is valid for the sessions you start in that folder.

```
{
  "format": 1,
  "settings": { "wild": false }
}
```

A project cannot turn wild mode on. gatto does not start with `true` in that file.

## What still asks

- a write to `~\.gatto\`, except to its `mailbox\`
- a command that names `~\.gatto\`, except its records, such as `sessions\` and `cache\`, and the folders of your skills
- a write to `~\.claude\skills\`

## Wild mode or --yes

`gatto --yes` also stops the questions, for one start. It keeps the model inside the project folder, and refuses what wild mode still asks (scripts.md).
