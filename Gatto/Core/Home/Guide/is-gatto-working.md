# Is gatto working?

`gatto doctor` looks at your setup and prints one line for each thing it checks. It changes nothing. `✓` is good, `✗` is a problem and ends with what to run or fix, `i` is information. Its exit code is 1 if a line has `✗`.

```
✗ server reachable: http://127.0.0.1:1235 unreachable · run: gatto serve start my-model
✓ gatto.json parses (C:\Users\you\.gatto\gatto.json)
✓ models: 1 model(s) under C:\Users\you\.gatto\models, weights root C:\Users\you\.gatto\weights, all consistent
```

A `✗` on **server reachable** is normal when no model is running. Start one, or start a session, and look again (serve-a-model.md).

- **gatto.json**: the settings file can be read. Fix this first: other lines cannot be computed without it (change-a-setting.md).
- **endpoint**: each server or hosted service you added answers (other-servers.md).
- **models**: each profile can be read and its files exist (model-profile.md).
- **roles** and **extensions**: each role file is valid, and each script compiles (write-a-role.md, extensions.md).
- **llama_server**: the engine exists, starts and says its version.
- **permissions**: what you always allow in this folder (permission.md).
- **context files**: the `GATTO.md` files a session here reads (gatto-md.md).
- **project settings**: which keys this folder's `.gatto\config.json` sets, or what is wrong in it (change-a-setting.md).
- **memory**: on or off, and how many facts this project has (memory.md).
- **sessions**, **blobs** and **mailbox**: how much disk your conversations, their pictures and letters use (sessions.md).
- **updates**: if a newer gatto exists. Doctor asks GitHub each time you run it.

More lines appear only when they apply: a running server, a model file in Downloads, a project that changes when the summary is made, the contrast of a role's colour.

`gatto status` is shorter. It shows where gatto keeps its files, the endpoint, the default model, the role, the servers that run now, and how many sessions this folder has.

If the lines are all good and something is still wrong, see it does not start, or does not answer (does-not-start.md) and it is slow, or uses no tools (slow-or-no-tools.md).
