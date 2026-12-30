# Write a role

Make a file in `~\.gatto\roles\`. Its name is the name of the role. This one, saved as `tester.json`, is the role **tester**, and `gatto <role>` starts it:

```
{
  "description": "Runs the tests and explains what fails.",
  "append": "Run the tests first. Explain each failure in one sentence. Change nothing.",
  "tools": ["read_file", "glob", "grep", "shell"]
}
```

Every key is optional. gatto refuses a file with a key it does not know, and says which.

## What the model is told

- `append`: your instructions, added to gatto's own
- `raw`: `true` leaves gatto's own instructions out
- `context_files`: `false` leaves out `GATTO.md` when the model calls this role as a subagent (subagents.md)
- `first_message`: a first line from the model, before you type

## What it can do

- `tools`: the only tools it has. Without this key it has all of them (tools.md)
- `write_dir`: one folder inside the project. The file tools can write only there. It does not limit `shell`
- `gates`: `["citations"]` tells you when the answer names a web address that the session never showed

## Which model

- `model` and `endpoint`: the model and the server to use
- `thinking`: `none`, `low`, `medium`, `high`, `xhigh` or `max` (thinking-and-effort.md)

## As a subagent

- `description`: one line that tells the model when to use the role
- `turns`: how many rounds it has as a subagent, 10 if you do not say
- `callable`: `false` if the model must not use it

## How it looks

- `avatar`: the drawing in the banner, 1 to 40 rows of text
- `tint`, `tint_light`: its colour as `#rrggbb`, and the one for a light theme

## From a character card

`/card <path>` makes a role from a character card, a PNG or JSON file.
