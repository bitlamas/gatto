# Is gatto working?

`gatto doctor` looks at your setup and prints one line for each thing it checks. It changes nothing. `✓` is good, `✗` is a problem with what to run or fix under it, `i` is information, and `·` is a check that waits for a problem on another line. Its exit code is 1 if a line has `✗`.

```
  home ~\.gatto · folder ~\code\my-project

i server         not running · gatto starts my-model by default
✓ gatto.json     parses
✓ models         1, all consistent
✗ project        unknown key in .gatto\config.json settings: wilde
                 fix .gatto\config.json
· memory         not checked, the project's file is refused
```

The top line names the folder where gatto keeps its files and the folder you are in. The other lines name a path only if it is not in its usual place, or if you must open the file.

- **server**: the server of your default model answers. It is normal that it does not run between two sessions (serve-a-model.md).
- **gatto.json**: the settings file can be read. Fix this first: other lines cannot be computed without it (change-a-setting.md).
- **endpoints**: each server or hosted service you added answers (other-servers.md). A server of your own on this PC can be off: that is a problem only if gatto starts on it.
- **models**: each profile can be read and its files exist (model-profile.md).
- **roles** and **extensions**: each role file is valid, and each script compiles (write-a-role.md, extensions.md).
- **engines**: each llama.cpp that `gatto.json` or a profile names exists and starts.
- **permissions**: if you always allow something in this folder (permission.md).
- **context files**: the `GATTO.md` files a session here reads (gatto-md.md).
- **project**: which keys this folder's `.gatto\config.json` sets, or what is wrong in it (change-a-setting.md).
- **memory**: on or off, and how many facts this project has (memory.md).
- **sessions**, **blobs** and **mailbox**: how much disk your conversations, their pictures and letters use (sessions.md).
- **updates**: if a newer gatto exists. Doctor asks GitHub each time you run it.

More lines appear only when they apply: a running server, a model file in Downloads, a project that changes when the summary is made, the contrast of a role's colour.

`gatto status` is shorter. It shows where gatto keeps its files, the endpoint, the default model, the role, the servers that run now, and how many sessions this folder has.

If the lines are all good and something is still wrong, see it does not start, or does not answer (does-not-start.md) and it is slow, or uses no tools (slow-or-no-tools.md).
