# The first run

`gatto setup` gets gatto ready to use. The first `gatto` on a PC with no model opens it by itself. It has five steps. gatto asks before each download, and `Esc` leaves or goes back.

1. **machine** shows how much memory this PC has and how much of it a model can use. It asks nothing.
2. **engine** finds llama.cpp, the program that runs a model, or downloads the build for your graphics card from its GitHub releases. gatto is tested with release b13418. To use a server you start yourself, choose that option here (other-servers.md).
3. **model** lists the models that fit this PC and downloads the one you pick from Hugging Face (choose-a-model.md, add-a-model.md).
4. **check** starts the model and gives it five small tasks with gatto's real tools (check-a-model.md). You can skip it or stop it. The model is then set up, unchecked.
5. **done** can ask to install gatto on your PATH (install.md), and asks if gatto may look for updates once a day (update.md). Then it shows what it set up.

## What it writes

- `~\.gatto\gatto.json`, your settings
- `~\.gatto\models\<model>\profile.json`, how gatto starts that model
- `~\.gatto\weights\`, the model files, unless you chose another folder
- `~\.gatto\llama\<release>\`, the engine, if gatto downloaded it
- a copy of gatto and an entry on your PATH, if you said yes to the install

Setup writes the settings and the profile after the model step, because the check needs them. If you leave before that, no settings are written, and a file it finished downloading stays on the disk.

## After it

When setup closes, its result stays in the terminal.

Open a new terminal in a project folder and type `gatto`. You can run `gatto setup` again at any time. To add another model, run `gatto model`.
