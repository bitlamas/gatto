# The screen and the keys

Type at the bottom and press `Enter` to send. `Esc` stops an answer. `Ctrl+C` two times leaves gatto.

## What you see

- **The banner**, at the top: the cat, the version, the model, and the role if there is one.
- **The conversation**. The marks at the left say who speaks: `❯` is you, `●` is the model, `○` is a tool, and `⟆` is gatto itself.
- **The line above your message**, while the model works: a small cat, and how long this answer has taken.
- **The last line**: the folder, the git branch, the model and its thinking level, the tokens sent and received, and how full the context is, for example **ctx 42%**.

## Write a message

- `Shift+Enter`, or `\` and then `Enter`: a new line. Some terminals do not send `Shift+Enter`
- `↑` and `↓`: your earlier messages
- `Tab`: complete a command that starts with a slash
- `Alt+V`: attach the picture in the clipboard (pictures.md)
- `Ctrl+←`, `Ctrl+→`: move one word
- `Ctrl+W`: delete the word before the cursor
- `Ctrl+A`: select all. `Ctrl+U`, or `Esc` two times: delete all of it

## While the model works

- You can type. The model gets your message after the tool it uses now, or when the answer ends. A command such as `/compact` waits for the end.
- `↑` on the first line takes every waiting message back, so you can change it.
- `Esc` stops the answer when you have typed nothing. `Ctrl+C` stops it also when you have.

## Read and copy

- `PgUp`, `PgDn` or the mouse wheel: scroll
- `Ctrl+R` or a click: open and close a tool's output or the thinking. `Ctrl+↑` and `Ctrl+↓` move between them
- drag with the mouse, then `Ctrl+C`: copy
- `Shift+Tab`: turn wild mode (wild-mode.md) on or off

## If the screen looks plain

gatto uses simple signs in a console that cannot draw its marks, such as the classic Windows console. It works the same. Windows Terminal shows all of them. When the output goes to a file or another program, gatto prints lines only.
