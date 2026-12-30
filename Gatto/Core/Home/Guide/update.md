# Update

Run `gatto update` in a terminal. It shows the new version, asks, downloads it, checks the file and puts it in place. Your settings, models and conversations stay.

## What it does

- It compares the download with the sha256 on GitHub. If they are different, it changes nothing.
- Sessions that are open continue with the old version. Start them again to get the new one.
- It also offers the llama.cpp release that this gatto is tested with. Stop your models first, with `gatto serve stop --all`. It does not change a llama.cpp that you chose yourself.
- It keeps the roles and extensions you changed as they are.

## If it does not update

- **gatto isn't installed on this machine**: you run gatto from a folder. Download the new zip and replace the file, or let `gatto setup` install it.
- **couldn't reach GitHub just now**: try again later.
- If gatto does not start after an update, see it does not start (does-not-start.md).

## Know when there is a new version

If you said yes in setup, gatto asks GitHub at most one time a day and shows a line when it starts. To change this, set `update_check` in `gatto.json`. `gatto --version` shows the version you have. Extensions from other people have their own update (extensions.md).
