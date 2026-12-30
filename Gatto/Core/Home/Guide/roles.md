# Roles

A role changes how gatto works for one kind of job: which tools the model has, what it is told and which model runs. Start in one with `gatto reader`, or type `/role reader` in a session.

## The roles that come with gatto

- **guide**: answers questions about gatto from this manual, which gatto keeps in `~\.gatto\guide\`. The model can also call it for you when you ask about gatto.
- **reader**: reads, searches and explains. It cannot write a file or run a command. Use it to learn a project.
- **researcher**: searches the web and writes what it finds, with the sources, in a file in `research\`. It cannot write in other folders and cannot run a command.
- **reviewer**: reads the files you name and lists what is wrong, with file and line. It cannot change them. It cannot run git, so give it the diff as text.
- **raw**: gatto without its own instructions to the model. It has all the tools. Use it to see a model as it is.

Without a role, which is **default**, the model has every tool.

## Commands

- `/role`: the role in use
- `gatto -h`, in a terminal: the names of all your roles
- `/role <name>`: change to another role in the same conversation
- `/role default`: back to no role

⚠ After a change of role, a local model reads the whole conversation again, because its instructions are new. In a long conversation this can take minutes.

## Change one, or make your own

The files are in `~\.gatto\roles\`. You can change them, and an update keeps your changes. A new file there is a new role (write-a-role.md).

The model can also give a job to a role, except to one whose file sets `callable` to `false`, as **researcher** does (subagents.md).
