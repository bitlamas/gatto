# Subagents

Yes. The model can start a second copy of itself with `run_agent`, give it one job, and get back only the answer. Ask for it in plain words, for example **use a subagent to find every place this function is called**.

## Why

The second copy has its own empty context. It can read many files, and your conversation gets only its answer and not the text of the files.

## What it can do

- It has `read_file`, `write_file`, `edit_file`, `glob`, `grep` and `shell`. It has no extension tools, so it cannot search the web.
- It never has a tool that your own role leaves out.
- gatto asks you before it starts one that can write a file or run a command. One whose role only reads, such as **guide**, **reader** or **reviewer**, starts with no question.
- For its own work it asks you for permission in the same way (permission.md).
- It reads the project's `GATTO.md`. It does not get your conversation, the memory or the skills.
- It cannot start another subagent.

## Roles

The model picks a role for the job. **default** has no role text. Each file in `~\.gatto\roles\` is one more, unless it has `callable` set to `false` (write-a-role.md).

A subagent stops after 10 rounds, or after the number in `turns` of its role. The model then gets what it has.

## Which model it uses

It uses the model of your session. With a local model, gatto refuses a role that names another model, and tells the model why. With a hosted model, a role can name another model of the same endpoint.
