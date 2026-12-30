# Extensions

An extension is a C# script in `~\.gatto\extensions\` that adds a tool or a command. Type `/extensions` to see yours and turn one on or off. This works at once, but a script that was off when gatto started loads at the next start. gatto loads extensions from this folder only, never from a project that you cloned or downloaded (downloaded-projects.md).

## Add, update or remove one

In a session, or in a terminal with `gatto extensions` and the same words:

- `/extensions list`: what the repositories you added offer
- `/extensions add <name>`: install one from there, or bring back one that comes with gatto
- `/extensions update <name>`: get the newer file. It asks first if you changed yours
- ⚠ `/extensions remove <name>`: delete the script with its settings and its secrets, after a question

To get extensions from other people, add their repository (extension-repositories.md). You can also put a `.csx` file in the folder yourself, or write one (write-an-extension.md).

## The extensions that come with gatto

- **web_search**: search the web and read a page
- **ask_user**: the model can ask you a question with choices
- **undo**: `/undo` puts a changed file back
- **cards**: `/card` makes a role from a character card

## Why gatto asks about a script when it starts

An extension runs inside gatto and can do all that gatto can. So gatto asks before it loads a script that you put there yourself, and asks again when the file changed. **No, turn it off** is the first answer. With `gatto -p` nobody can answer, so gatto does not load the script, and the output names it.

## If one does not work

- `gatto doctor` shows the error of a script that does not compile.
- `/tools` shows which tools this session has, and from which extension.
- **needs api …**: the extension is for a newer gatto. Update gatto (update.md).
- If you change a script that comes with gatto, its tools can ask for permission where they did not before. An update of gatto keeps your copy.
