# A project you downloaded

No. A project that you cloned or downloaded cannot add a tool to gatto or give itself a permission. Opening it runs nothing. But its text can give the model instructions, so read each question before you say yes.

## What gatto reads from a project

- `GATTO.md`: the model gets its text at the start (gatto-md.md)
- `.gatto\skills\`: the model sees the name and the description of each skill, and can read it (skills.md)
- `.gatto\memory\`: the facts in it, if memory (memory.md) is on
- `.gatto\config.json`: settings for the sessions in that folder, such as the colours, the mouse and which notes gatto reads (change-a-setting.md). `gatto doctor` shows which ones it sets

## What a project cannot do

- It cannot bring an extension. gatto loads extensions only from `~\.gatto\extensions\`.
- It cannot bring a role or a model's profile, and it cannot change `~\.gatto\gatto.json`.
- It cannot turn on wild mode (wild-mode.md), or allow a tool.
- It cannot turn off the sandbox (sandbox.md).

## A safe start

1. Start with `gatto --sandbox`.
2. Leave wild mode off.
3. Ask the model what the project does before you let it run something. Reading runs nothing.
4. ⚠ A build or a test runs the project's own code. Say yes to it only if you trust the project.

A file can contain text that tells the model to do something else. gatto cannot detect this. The question before each write and each command is your protection.
