# gatto on Linux

gatto runs on 64-bit Linux with an x64 processor. It works as on Windows, but for the points on this page. Where another page writes `~\.gatto\`, the folder is `~/.gatto/`. The commands that the model runs are bash commands, not PowerShell. The work audition (work-audition.md) runs on Windows only.

## Install it

1. Download the file that ends in `-linux-x64.tar.gz` from the latest release (https://github.com/bitlamas/gatto/releases/latest).
2. Extract it: `tar xzf gatto-*-linux-x64.tar.gz`
3. Run `./gatto`. On a PC with no model yet, it opens setup (first-run.md).

Setup asks **Should gatto install itself?** If you say yes, it copies the program to `~/.local/share/gatto/` and makes the link `~/.local/bin/gatto`. If that folder is not on your PATH, gatto adds one line to the startup file of your shell, with the mark `#added by gatto`. For fish, the line is in a file of its own, `~/.config/fish/conf.d/gatto.fish`. gatto knows bash, zsh, fish and sh. For another shell, put `~/.local/bin/` on your PATH yourself. It needs no root. Open a new terminal, and `gatto` works in any folder.

gatto needs OpenSSL 3. If your system does not have it, gatto names the package to install.

## The sandbox

The sandbox (sandbox.md) needs bubblewrap, the program `bwrap`, from your package manager. If you see **sandbox did not start**, the session runs **without** it. In the sandbox:

- ⚠ a command can read the whole disk, your keys and gatto's settings too
- a command can write only in the project, the NuGet folders, the folders you add and a `/tmp/` of its own. The file tools do not find a file there by its `/tmp/` path, and gatto then says in which folder it is
- programs that need the screen, the desktop bus, Docker or tmux do not work, and `sudo` is refused
- ⚠ the network and the SSH agent stay open, so a command can log in to other computers with your keys
- a process that a command leaves running ends with that command. A background command (background-commands.md) continues until you leave gatto
- on WSL, a command cannot start Windows programs

⚠ If gatto says **X11 stays reachable on this system**, a command in the sandbox can type in your other windows. The usual cause is a kernel older than 6.12.

## Pictures and links

- To paste a picture, install `wl-clipboard` (Wayland) or `xclip` (X11).
- To open a web address in the conversation, press `Ctrl` and click it.

## The login of an extension

gatto encrypts it with a key in the keyring of your desktop, through the program `secret-tool`. Without a keyring, as on many servers, gatto cannot keep such a login.

## Remove it

`gatto uninstall` asks what to remove (uninstall.md). It takes away the link and the line it added too. The key in the keyring goes only with `~/.gatto/`, and only if no other gatto folder in your home uses it.

⚠ To remove gatto without the command, first move your model files out of `~/.gatto/weights/` if you want to keep them. Delete `~/.local/share/gatto/`, `~/.local/bin/gatto`, `~/.gatto/`, `~/.net/gatto/`, the line with `#added by gatto`, and the entry **gatto extension secrets** in your keyring.
