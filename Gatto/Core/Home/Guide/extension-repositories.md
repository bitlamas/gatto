# Extension repositories

Run `/extensions repo add <owner>/<repo>` with the name of a GitHub repository. Then `/extensions list` shows what it offers, and `/extensions add <name>` installs one.

⚠ Nobody checks these extensions for you. An extension runs inside gatto with your rights: it can read your files and use the network, and gatto does not ask you about what its code does. Add a repository only if you trust its owner, or read the script first.

This page is about a repository of extensions that you add by its name. A project that you cloned cannot add a tool to gatto (downloaded-projects.md).

## Commands

- `/extensions repo list`: the repositories you added
- `/extensions repo add <owner>/<repo>`: add one. This installs nothing
- `/extensions repo remove <owner>/<repo>`: forget one. What you installed from it stays

In a terminal, use `gatto extensions` and the same words. If two repositories offer the same name, write `<owner>/<repo>/<name>`.

## What gatto checks

- The file must be the one that the repository's list describes, by its sha256. This finds a broken download. It does not find a bad extension.
- gatto never updates an extension by itself. `/extensions list` says when the repository has another version.
- gatto trusts the name of the repository. If its owner gives the name to another person, gatto cannot know.

## Messages

- **the index and the file do not match**: the author changed the repository some minutes ago. Try again in five minutes.
- **runs only at a terminal**: a script or a model started the command. gatto lets only a person add, update or remove an extension.
- **answered 404**: there is no such repository, or it has no list of extensions.
- **index not read**: gatto cannot use the list of this repository.

To offer your own extensions, see write an extension (write-an-extension.md).
