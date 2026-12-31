# The sandbox

Start with `gatto --sandbox`, or type `/sandbox on` in a session. Windows then refuses every write that a command makes outside the project.

## What it limits

This is for Windows. On Linux, reading and the network are open too, and some other things are closed (linux.md).

- The `shell` tool and all that it starts can write in the project, in the NuGet cache and in the folders you add. If the project is in a git repository, the project is the whole repository.
- It does not limit reading, and it does not limit the network.
- It does not limit `write_file` and `edit_file`, which ask you first (permission.md).

## Turn it on for every session

In `gatto.json`, with other folders that commands can write to:

```
"sandbox": {
  "enabled": true,
  "grants": ["D:\\builds"]
}
```

A project can turn it on for itself, in its `.gatto\config.json`. A project cannot turn it off and cannot add folders.

```
{
  "format": 1,
  "settings": { "sandbox": { "enabled": true } }
}
```

## Turn it off

Leave gatto and start it again without the option. The sandbox stays on until gatto closes. `/sandbox` shows if it is on.

## If a command fails in it

- **writes outside … are refused**: the command needs another folder. Add the folder to `sandbox.grants`.
- **writes to the registry are refused**: the program keeps its settings in the registry. It cannot run in the sandbox.
- **sandbox did not start**: Windows could not protect the folder in the message, or that folder contains gatto's own folder. The session runs **without** the sandbox.

## Limits of the protection

The sandbox stops mistakes. It is not a wall against a program that wants to do harm. A program that already runs outside it, such as a build server, can still write for the command. Other programs with low rights, such as a browser tab, can write in the project while the sandbox is on.
