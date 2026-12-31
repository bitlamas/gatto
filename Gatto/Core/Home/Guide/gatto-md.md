# GATTO.md

Type `/init` in a session in your project. The model reads the project, asks you some questions and writes a `GATTO.md`. You can also write the file yourself. gatto gives its text to the model at each start.

## What to put in it

- what the project is, in one or two sentences
- the commands to build, run and test it
- where things are
- rules that are not usual, and what not to change

Keep it short, because the model reads all of it in each session. For a procedure that you need only sometimes, write a skill (skills.md).

## Which files gatto reads

In this order:

1. `~\.gatto\GATTO.md`: for every project, for example the language you want answers in
2. `GATTO.md` in each folder above yours, from the top of the drive down
3. `GATTO.md` in the folder where you started

It does not read the ones in the folders below. If two files disagree, tell the model in the nearest file which one is right.

## When a change starts to work

At the next start, `/new` or `/role`, and after a summary (context.md).

## Use the file of another AI tool

gatto can read `AGENTS.md`, or `CLAUDE.md` if there is no `AGENTS.md`, in a folder that has no `GATTO.md`. Set this in `gatto.json`, or in one project's `.gatto\config.json` (change-a-setting.md):

```
"context_files": { "compat": true }
```

The same key also adds the skills in `.claude\skills\` (skills.md).

## Notes for people only

The model does not get the text between `<!--` and `-->`. `gatto doctor` shows which files gatto reads.
