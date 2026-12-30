# Commands that keep running

Yes. Ask for it in plain words, for example **start the dev server in the background**. The model starts the command and continues to work with you.

## What you see

- Each command gets a number. The last line of the screen says how many run, for example **2 shells**.
- When a command ends, gatto gives its output and exit code to the model. If the model is not at work, it answers this at once.

## Commands

- `/tasks`: list the commands that run
- `/tasks kill <n>`: stop one. You can do this while the model works

⚠ `/new` and `/quit` stop all of them. A command cannot continue after gatto closes.

## How long a command can run

A command that is not in the background stops after two minutes, unless the model asks for more time. A command in the background has no limit, unless the model sets one.

## Where it does not work

With `gatto -p` and in a subagent, a command always runs in the foreground, and the model waits for it.
