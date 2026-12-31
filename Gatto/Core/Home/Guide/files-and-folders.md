# Files and folders

All of it is in `~\.gatto\` and in a `.gatto\` folder in each project. Most of it is text that you can read and change. The sign `~` is your user folder, `C:\Users\<you>`.

## In your user folder

- `gatto.json`: your settings (change-a-setting.md)
- `GATTO.md`: your notes for every project, if you wrote one (gatto-md.md)
- `models\`: one folder for each model, with its profile (model-profile.md)
- `weights\`: the model files. `weights_root` names another folder
- `llama\`: the engine gatto downloaded
- `roles\`, `extensions\`: the ones that came with gatto, and yours
- `guide\`: this manual as text, one file for each subject. gatto writes it again with each new version, so do not change it
- `skills\`: your skills (skills.md)
- `sessions\`, `blobs\`: your conversations and their pictures (sessions.md)
- `undo\`: copies of changed files (undo-a-change.md)
- `permissions\`: what you allowed in each project
- `secrets\`: keys and logins that an extension keeps, encrypted
- `servers\logs\`: the output of each model's server
- `audition\`: the reports about your models
- `history.txt`: the messages you typed, for the `↑` key
- `cache\`: answers from Hugging Face that gatto keeps. You can delete it
- `profile\`: the memory, the letters and the settings of sessions you start in your user folder

## In a project

- `GATTO.md`: notes that you write
- `.gatto\config.json`: the project's settings, if you wrote any (change-a-setting.md). After `/init`, git ignores it
- `.gatto\memory\`, `.gatto\mailbox\`: facts and letters. git ignores them
- `.gatto\skills\`: the project's skills. git does not ignore them

## Which part is large

`weights\` and `llama\`. `gatto doctor` shows the size of the conversations, pictures and letters.

## Use another folder

Set the environment variable `GATTO_HOME` to a folder. gatto then keeps its settings, models and conversations there. The folder it used before stays as it is, and gatto does not read it.
