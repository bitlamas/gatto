# Memory

gatto keeps short facts about each project, and gives the model a list of them at each start. The model writes a fact when it learns something useful. To add one yourself, type `/remember the tests need the server first`.

## Where the facts are

In `.gatto\memory\` in the folder where you started, one small text file for each fact. You can read, change or delete them in any editor. gatto keeps this folder out of git.

## How it works

- The model sees the first line of each fact, and reads the full file if it needs more.
- A new fact is in the list from the next session or `/new`, not in the same conversation.
- `/compact` also writes the facts worth keeping. The summary gatto makes alone at 80% does not.
- The model can search the facts and the project's old conversations with `recall_memory`. Ask **what did we decide about the login?**

## Correct or forget a fact

Ask for it: **forget the fact about the server**. Or delete the file.

## If it does not remember

- The facts belong to one folder. If you start gatto in a subfolder, it does not read the facts of the folder above.
- With very many facts, not all fit in the list. The model can still search them.
- A role can leave the memory tools out (roles.md). A subagent (subagents.md) has no memory.

## Turn it off

Set `memory.enabled` to `false` in `gatto.json`, or in one project's `.gatto\config.json` (change-a-setting.md). The files stay. For a rule that must always apply, use GATTO.md (gatto-md.md), which the model reads in full.
