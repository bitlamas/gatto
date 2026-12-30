# Uninstall

Run `gatto uninstall` in a terminal. It asks what to remove, shows a list of what goes and what stays, and asks one more time. The first answer always keeps your things.

## What it removes

- the program, and its folder in your PATH
- ⚠ your settings, profiles, conversations and memory facts in `~\.gatto\`, only if you choose **Remove them too**. You cannot get them back
- the llama.cpp that gatto downloaded, together with `~\.gatto\`

## What it never removes

- Model files. They are the largest part, often many gigabytes. Delete them yourself in `~\.gatto\weights\` or in the folder you chose.
- A llama.cpp that you installed yourself.
- Files in your projects: `GATTO.md`, `.gatto.json` and the `.gatto\` folder.
- The files you made so that another AI tool gets letters (letters-to-others.md).

## If something stays

Another gatto or a model's server holds the files. Close it, and delete the folder. gatto makes no service and no scheduled task.

## Remove it without the command

On Linux, see gatto on Linux (linux.md).

⚠ Your model files can be in `~\.gatto\weights\`. Move them first if you want to keep them. Your settings, conversations and memory facts are in `~\.gatto\` too.

Delete `gatto.exe` and `~\.gatto\`. An installed gatto is in `%LOCALAPPDATA%\Programs\gatto\`. Remove that folder from your PATH also.
