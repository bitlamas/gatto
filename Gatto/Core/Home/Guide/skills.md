# Skills

A skill is a folder with a `SKILL.md` file that explains one procedure. The model sees the names and descriptions of your skills, and reads the file when your request fits. You can also run one with `/<name>`.

## Write a skill

Make `~\.gatto\skills\deploy\SKILL.md`:

```
---
name: deploy
description: build the site and publish it
---
1. Run the build and stop if it fails.
2. Copy the public folder to the server.
```

- **name**: one word of letters, digits, `-`, `_` and `.`. Without it, gatto uses the folder's name.
- **description**: say when to use the skill, because the model decides from this line. gatto cuts it after 300 characters.

## Run it yourself

`/<name> the test site` sends the instructions with your words. They go where the file has `$ARGUMENTS`, or on the last line.

## Where gatto looks

- `~\.gatto\skills\`: for every project
- `.gatto\skills\` in the folder where you started
- the folders above it, if `skills.parents` is `true`
- `.claude\skills\`, yours and the project's, if `context_files.compat` is `true`

If two skills have the same name, the first place in this list wins.

## If the model does not use it

- Type `/skills`. It lists each skill, and each folder gatto refused with the reason.
- A new skill is read at the next start or `/new`.
- Write a clearer description, or run it with its name. A name that is also a gatto command runs the command.
- The role must have `read_file`, and must not be a raw role.
- With many skills, gatto leaves the newest out of the list. `/skills` says which.
