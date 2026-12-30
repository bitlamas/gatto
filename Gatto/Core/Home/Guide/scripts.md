# Use gatto in a script

Run `gatto -p "your question"`. gatto does one job, prints the answer and exits. The model's server must run already, because `-p` does not start one. Start it with `gatto serve start`:

```
gatto serve start my-model --detach
gatto -m my-model -p "list the TODO comments in src" > todo.txt
```

## Permission

Nobody can answer a question in a script, so gatto refuses each write and each command that you did not allow before.

⚠ With `--yes`, a model can change and delete files in the folder with no question. Use a folder you can lose or one that is in git.

`--yes` allows writes and commands inside the folder. It refuses writes, commands and also reads outside it, except in the folders you allowed before. It works in a session in the same way.

gatto judges a command by its text, and says what in it goes outside. It does not see a path that the command makes while it runs. Add `--sandbox`, which refuses what a command writes outside the folder.

## The output

- The answer goes to standard output.
- Everything else goes to standard error. Its last line is JSON with `outcome`, `rounds`, `session_path`, `last_error` and `schema_version`. If the server does not answer, this line is missing.

## The exit code

- `0`: the model finished its answer
- `1`: something failed on the way, for example the server did not answer
- `2`: gatto did not start the job. An option or a settings file is wrong

## More

- `gatto reader -p "..."` uses a role (roles.md)
- `gatto --continue -p "..."` continues the last conversation in this folder
- `gatto -p "/my-skill ..."` runs a skill (skills.md). Other slash commands do not work here
