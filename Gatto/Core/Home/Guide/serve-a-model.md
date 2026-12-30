# Start and stop a model

gatto starts the model's server itself when a session needs it. The server continues to run after you leave gatto, so the next session starts fast. To stop it and free its memory, run `gatto serve stop`.

## Commands

- `gatto serve status`: which servers run, on which card and port
- `gatto serve start <model>`: start it here and show the server's own output. It stops when you close the terminal
- `gatto serve start <model> --detach`: start it and give the terminal back
- `gatto serve stop <model>`: stop that one. With no name, gatto stops the only server, or asks which one
- `gatto serve stop --all`: stop every server gatto started

With no model, `start` takes the default one. A script can read `gatto serve status --json` and `gatto serve start --detach --json`. `gatto -p` never starts a server.

## When gatto starts and stops it

- To stop gatto from starting a model by itself, set `auto_serve` to `false` in its `profile.json`.
- To stop the server each time you leave gatto, set `on_exit.stop_server` to `true` in `gatto.json`. Do not set it if two gatto windows use one server.

## The port

Each profile names a `port`. If another program holds it, gatto takes the next free port and tells you. A session finds the model on the port it got. More than one model can run at the same time, each on its own port, if the memory is enough.

## The graphics card

On a PC with more than one card, the order of the cards can change between starts. To hold a model on one card, write two keys in `profile.json`:

- `extra_args` with `"-dev"` and the card's index name as two entries
- `device` with the card's full name, as `llama-server --list-devices` prints it

It needs both. The first gives the card to the engine, and the second lets gatto find that card again at each start. If the engine does not list that name, gatto does not start the model, and it shows the names the engine does list.

## Who can use the server

Only programs on this PC can reach it. To refuse those too, set `api_key` in the profile. gatto warns you if you open the server to the network without a key.
