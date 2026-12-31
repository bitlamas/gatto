# Settings: the screen and the session

These keys of `~\.gatto\gatto.json` change how a session looks and works. A change is valid from the next start (change-a-setting.md).

- `theme` (dark | light | auto, default "auto"; home or project): colour palette. auto probes the terminal background.
- `glyphs` (auto | unicode | ascii, default "auto"; home or project): which glyph vocabulary to draw. auto reads the host: unicode on Windows Terminal and VS Code, ascii on a legacy console with no glyph for the marks.
- `reasoning` (collapsed | expanded, default "collapsed"; home or project): how reasoning is displayed. collapsed streams then folds to one row, expanded stays open.
- `think` (boolean; home): thinking on or off at the start of a session, for a model that has only these two. absent is on. a level saved for the model wins.
- `alt_screen` (boolean, default true; home or project): use the alternate screen. false keeps gatto on the main screen and in native scrollback.
- `on_exit` (object; home): what gatto does when you leave it.
- `on_exit.dump` (boolean, default false; home or project): print the whole transcript to the main screen when gatto exits.
- `on_exit.stop_server` (boolean, default false; home or project): stop llama-server when you leave gatto with /quit or with Ctrl+C. closing the window does not stop it. leave this off when two gatto windows use one server, because the first window to quit stops the server for both.
- `default_role` (string or null; home): the role a bare gatto runs. absent or default means no role, and any other name must be a file under roles\.
- `mouse` (object; home): the mouse in the full-screen face.
- `mouse.enabled` (boolean, default true; home or project): capture the mouse for wheel scrolling and click to expand. off when alt_screen is false.
- `mouse.wheel_lines` (integer, default 3; home or project): lines scrolled per wheel notch.
- `mouse.copy_on_select` (boolean, default false; home or project): copy a mouse selection to the clipboard when the drag ends.
- `auto_compact` (number or false, default 0.8; home or project): when to compact the conversation, as a fraction of the context window. false turns it off.

The colour and the drawing of one role are in its file (write-a-role.md).
