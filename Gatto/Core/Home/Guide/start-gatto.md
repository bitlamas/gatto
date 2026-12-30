# Start gatto

Open a terminal in the folder of your project and type `gatto`. That folder is the project gatto works on.

## Start a session

- `gatto`: a session, with no role unless `default_role` names one
- `gatto reader`: a session in a role, here `reader` (roles.md)
- `gatto --continue`: the last conversation in this folder. With a name or an id after it, that conversation (sessions.md)
- `gatto -p "what does this project do?"`: one answer, then it exits (scripts.md)

## Options

- `-m <model>`: use this model (switch-model.md)
- `-e <endpoint>`: use this endpoint, a name under `endpoints` (other-servers.md)
- `--effort <level>`: how much the model thinks, with `-p` and `gatto audition` only (thinking-and-effort.md)
- `--yes`: do not ask, and refuse what leaves the project folder (scripts.md)
- `--sandbox`: the model's commands can write only inside the project and a few folders that tools need (sandbox.md)
- `--version`, `-h`: the version, the short help

## Commands

- `gatto setup`: set gatto up (first-run.md)
- `gatto model`: add a model (add-a-model.md)
- `gatto serve start`, `stop`, `status`: the server of a model (serve-a-model.md)
- `gatto audition --lite`: test a model in five tasks (check-a-model.md)
- `gatto audition`: measure a model on longer work (work-audition.md)
- `gatto doctor`, `gatto status`: what is wrong, and what is set (is-gatto-working.md)
- `gatto extensions`: list, add, update or remove extensions (extensions.md)
- `gatto sessions sweep <date>`: delete old conversations, after a question (sessions.md)
- `gatto inbox open`, `off`: letters to another harness (letters-to-others.md)
- `gatto update`: install a newer gatto (update.md)
- `gatto uninstall`: remove gatto (uninstall.md)

Inside a session, commands start with a slash (slash-commands.md).
