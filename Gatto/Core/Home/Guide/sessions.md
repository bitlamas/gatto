# Sessions

To continue the last conversation in a folder, open a terminal in that folder and run `gatto --continue`. gatto saves each conversation on this PC while you work, so there is nothing to save by hand.

## Continue a conversation

- `gatto --continue`: the last one in this folder. If the folder has none, gatto says so and exits
- `gatto --continue <name>`: the one with this name, from any folder
- `gatto --continue <id>`: the one with this id. Its first characters are enough, if no other id starts with them. The id is the file's name in `~\.gatto\sessions\`

With a name or an id, gatto goes to the folder of that conversation.

## In a session

- `/name <text>`: give the conversation a name. The name also shows on the terminal's tab
- `/new`: start again with an empty conversation. The old one stays saved
- `/save`: write the last answer to a new file in this folder. `/save <path>` chooses the file. gatto never writes over a file that exists
- `/quit`, or `Ctrl+C` two times: leave

After you leave, the model stays loaded, so the next session starts fast (serve-a-model.md).

## Delete old conversations

⚠ This cannot be undone. `gatto sessions sweep 2026-06-01` finds every conversation last used before that date, in all folders. It also finds the pictures that no other conversation uses. It shows how many there are and how much disk they use, and then it asks. A script can add `--yes`, which deletes with no question.

The files are in `~\.gatto\sessions\`. A long conversation has more than one, because each summary (context.md) starts a new file. To delete one conversation by hand, delete all of its files.
