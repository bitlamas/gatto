# It does not start, or does not answer

Run `gatto doctor`. Each line with ✗ is a problem, with what to do under it. If a model's server is the problem, `gatto serve start <model>` shows the server's own messages.

## gatto stops with a message about a file

- The message names the file and the key. Correct it in an editor (change-a-setting.md).
- After an update, a key can have a new name. The release page (https://github.com/bitlamas/gatto/releases/latest) lists them.

## server down

Nothing answers for this model. Run `gatto serve status`, and then `gatto serve start <model> --detach`. If you use a server of your own, start it, and see if `endpoints.<name>.base_url` is its address (other-servers.md).

## llama-server exited before it became ready

gatto shows the last lines of the server's output. All of it is in `~\.gatto\servers\logs\<model>.log`.

- **Memory**: lines about memory or allocation mean that the model is too large. Lower `context`, or use a smaller file (tune-a-model.md).
- **Unknown model or architecture**: the engine is too old for this model. Run `gatto update`.
- **A wrong option**: remove what you added to `extra_args`.
- **No lines at all**, with a CUDA build of llama.cpp that you downloaded: the CUDA files are not there. Download the zip that starts with **cudart** from the same release, and extract it into the same folder.

## Other messages

- **port … in use**: another program has the port. gatto takes the next free one, or you can change `port`.
- **the engine lists no card named …**: the card in `device` is not there. Correct or delete that key (serve-a-model.md).
- **Windows protected your PC**, or the file is gone: see install (install.md).

## If nothing here helps

Open an issue on GitHub (https://github.com/bitlamas/gatto/issues). Say what you did, what you expected and what happened, and add the output of `gatto doctor`. ⚠ It shows your user name in the paths. Remove it if you do not want to publish it.
