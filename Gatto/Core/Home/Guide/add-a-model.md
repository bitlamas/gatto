# Add a model

Run `gatto model` in a terminal of its own, not in a session. It lists models from Hugging Face that fit this PC, downloads the one you pick, and offers to check it. On a PC with no engine yet, run `gatto setup` first.

## Find a model

- `?` searches Hugging Face. You can type a name or paste a full repository id.
- `Tab` moves between the areas of the screen. In the files area you pick another quant.
- `a` also shows the models that are too big.
- `m` shows the models already on this PC, and `m` again goes back.

## Use a file you already have

Press `m`, then type the path of the `.gguf` file, or of a folder to look in. gatto already looks in its weights folder and in Downloads. For a file in Downloads it asks where the file must stay, because a cleanup of Downloads would delete it.

## Pause and resume a download

- `Space` pauses. The part you have stays on the disk, also after you close gatto. The next time, the first row of the list offers to resume it.
- `Esc` two times stops the download and deletes the part you have.

gatto refuses a download when the disk does not have room for it and 1 GB more.

## Use the new model

In a session, type `/model <name>` (switch-model.md). A second file of a model you have goes into the same profile and does not make a second model.

## Keep the models on another disk

- For new downloads, set `weights_root` in `gatto.json` to a folder, or type the folder on the screen that asks before the download.
- For a model you have, stop its server and move its files. Then write the new path in `files` in its `profile.json` (model-profile.md).

## Remove a model

gatto has no command for this. Stop the model's server. Then delete its folder in `~\.gatto\models\` and its files in the weights folder. If it was the default model, choose another one first with `d` in `/model`.
