# What gatto does

gatto is an assistant in a terminal window. You describe a job in plain words, and an AI model on your own PC does it with gatto's tools. The model is a file on your disk, so gatto needs no account and no subscription.

With the tools built into gatto, a model can:

- read a file, or look at a picture if the model can see (pictures.md)
- write a new file, or change part of one
- find files by name, and search inside them
- run a command and read what it printed, and leave it running (background-commands.md)
- keep notes about your project between sessions (memory.md)
- give a job to a second copy of itself (subagents.md)

The extensions that come with gatto let it search the web and read a page (search-the-web.md), ask you a multiple-choice question, and put a file back as it was (undo-a-change.md).

You can add more (extensions.md), and teach it a procedure (skills.md).

gatto reads files without a question. It asks before it writes a file, changes one or runs a command (permission.md).

Ask it about itself in the same way, for example **how do I change the model**. It answers from this manual, which is also on your PC, so it needs no internet.

## What it does not do

- It has no window with buttons and no web page. It runs in a terminal.
- It does not make pictures, sound or video.
- It does nothing on its own. A model works only on what you ask in a session, in a script or with a command such as `gatto audition`.
- It does not make a model better than it is. A small model can be wrong and sound sure, so read what it did.
- A project you open cannot give it new tools (downloaded-projects.md).
