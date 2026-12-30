# Undo a change

Type `/undo`. It lists the last ten changes the model made to files in this folder. Pick one and press `Enter`, and the file goes back to what it was before that change.

⚠ If the change made a new file, `/undo` deletes that file. The list marks such a change. With a path or a number, gatto does it at once and shows no list.

## Commands

- `/undo`: the list, the newest first
- `/undo <path>`: put back the last change of that file, if it is in the list
- `/undo <n>`: put back the change with that place in the list

You can undo an undo, because gatto keeps the file it replaces as one more entry.

## What it does not keep

- your own changes, in an editor or another program
- most changes a command makes. gatto sees the simple ones, such as a copy, a move, a delete or a write to a named file. It does not see what a script or a build does
- files outside the folder of the session, and files larger than 50 MB
- old entries. gatto keeps 500 entries or 200 MB, for all folders together, and deletes the oldest first

For work that matters, use git also.

## Where it is

The copies are in `~\.gatto\undo\`. `/undo` is an extension that comes with gatto. If you turn `undo` off, gatto keeps no copies (extensions.md).
