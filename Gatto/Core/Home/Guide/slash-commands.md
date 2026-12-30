# Slash commands

Type a command at the start of a message and press `Enter`. `Tab` completes it. `/help` shows this list in a session, with the commands your extensions add.

## The conversation

- `/new`: start again with an empty conversation (sessions.md)
- `/name <text>`: give this conversation a name
- `/save [path]`: write the last answer to a file
- `/compact`: make the conversation shorter (context.md)
- `/context`: what fills the context
- `/undo [n|path]`: put a file back (undo-a-change.md)
- `/tasks [kill n]`: the commands in the background (background-commands.md)
- `/quit`: leave

## The model

- `/model [name|quant]`: change the model or its file (switch-model.md)
- `/effort [level]`: how much it thinks (thinking-and-effort.md)
- `/role [name]`: change the role (roles.md)
- `/usage`: what is left of a hosted model's allowance, and what the session cost. `/login`, `/logout`: its login (other-servers.md)

## Permission

- `/permissions [all|revoke n]`: see and take back what you allowed (permission.md)
- `/wild [always|never]`, `/safe`: stop the questions, start them again (wild-mode.md)
- `/sandbox [on]`: keep commands inside the project (sandbox.md)

## What it knows and can use

- `/init`: write a `GATTO.md` for this project (gatto-md.md)
- `/remember <text>`: keep a fact (memory.md)
- `/tools`: the tools of this session (tools.md)
- `/skills`: the skills gatto found. `/<skill>` runs one (skills.md)
- `/extensions`: turn an extension on or off, add one (extensions.md)
- `/inbox [folder|off]`: let another AI tool write to gatto (letters-to-gatto.md)
- `/card <path>`: make a role from a character card (write-a-role.md)
- `/help`: the list and the keys

`/exit`, `/clear` and `/rename` also work. They are `/quit`, `/new` and `/name`.

`/compact`, `/remember`, `/init` and a skill go to the model, so they take time and use context.
