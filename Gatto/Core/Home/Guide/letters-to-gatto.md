# Letters to gatto

Type `/inbox`. gatto shows a folder and watches it. Another program on this PC, or you, can then put a text file that ends in `.md` in that folder, and the model reads it as a message and answers.

## Commands

- `/inbox`: open the inbox of this model and role, in `.gatto\mailbox\gatto\<model>\<role>\` in the project
- `/inbox <folder>`: watch another folder
- `/inbox off`: stop

The last line of the screen says **inbox** while it is open.

## How to write a letter

1. Write the whole text in a file with another ending, for example `question.tmp`.
2. Change its name to `question.md`. gatto then never reads a half-written file.

Say in the letter who you are and where to put the answer, because gatto does not send an answer by itself. After the model has read a letter, gatto moves it to `.gatto\mailbox\.archive\`.

## What you must know

- ⚠ A letter is the same as a message from you: the model can start to work on it while you are away. gatto asks the same questions as always (permission.md), and none in wild mode (wild-mode.md).
- Two AI tools can write to each other without end. Set `inbox.pause` to `true` in `gatto.json`, and the inbox stops after six letters with no message from you.
- To open the inbox at each start, set `inbox.enabled` to `true`.
- A letter that is too long for one tool result arrives as its path, and the model opens the file.
- Nothing uses the network. It does not work with `gatto -p` or in a console that shows only plain lines.

For letters in the other direction, see letters to another harness (letters-to-others.md).
