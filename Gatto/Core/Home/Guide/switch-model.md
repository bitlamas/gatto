# Switch model

In a session, type `/model` to pick a model from the list, or `/model <name>`. The conversation continues with the new model.

⚠ The new model must first read the whole conversation, so its first answer takes longer. If the server holds another model, gatto stops that model and starts the new one in its place. It asks before it does this.

## For this session, for one start, or for always

- `/model <name>`: this session only
- `gatto -m <name>`: this start only
- `d` on a row of `/model`: the default for each start. gatto writes it under `defaults` in `gatto.json`
- a role can name its own model, and `-m` wins over the role (write-a-role.md)

In the list, **loaded** is the model the server holds now. The arrow keys left and right change the thinking level of a model that has levels (thinking-and-effort.md).

## Change the file of a model

One model can have more than one file, for example a small quant and a large one. One of them is in use.

- `/model quant`: list the files of this model
- `/model quant <name>`: use another file from now on. If the server runs, it starts again with the new file, and gatto asks first
- `/model quant rm <name>`: take a file off the list. The file stays on the disk

To get another file, run `gatto model`, pick the same model and choose the other file (add-a-model.md).

## When /model does nothing

On a local server that gatto did not start, `/model` works only if the endpoint has a list of models. On a hosted model without a list, type the full name: `/model <name>` (other-servers.md).
