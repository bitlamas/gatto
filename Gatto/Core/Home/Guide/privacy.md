# What leaves this PC

With a local model, what you type and the files it reads stay on this PC. gatto has no account and sends no usage data.

## What goes to the internet, and when

- **A search or a page**: when the model uses `web_search` or `web_fetch`. The words of a search go to a search company. gatto asks you first, but not in wild mode (wild-mode.md) or with `--yes` (search-the-web.md).
- **A command**: a command the model runs can use the network, as it can when you run it.
- **The list of models and a download**: `gatto setup` and `gatto model` ask huggingface.co. `gatto setup` and `gatto update` get the engine from github.com, and `gatto update` gets gatto itself from there.
- **The check for a new version**: at most one time a day, and only if you said yes to it in setup. GitHub sees a request from your address. The setting is `update_check`. `gatto doctor` and `gatto update` also ask GitHub.
- **Extensions**: gatto gets the lists and scripts of the repositories (extension-repositories.md) you added from GitHub, when you list, add or update. An extension you add can use the network.

## With a hosted model

⚠ Everything in the conversation goes to that provider: your messages, the files the model read, the output of commands and your `GATTO.md`. The last line of the screen shows a mark before the name of a hosted model. gatto uses one only if you set it up (other-servers.md).

## What gatto keeps on this PC

- your conversations and pictures (sessions.md)
- copies of changed files (undo-a-change.md)
- your messages, for the `↑` key, in `~\.gatto\history.txt`

gatto does not encrypt these files. Each program that runs as you can read them. The page files and folders (files-and-folders.md) lists every place.
