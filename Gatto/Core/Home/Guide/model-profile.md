# A model's profile

Each model has a folder, `~\.gatto\models\<model>\`. The file `profile.json` in it holds the model's port, context and key, and how the server starts. `gatto setup` and `gatto model` write it. You can change it in a text editor.

A change starts to work when the model's server starts again: run `gatto serve stop <model>`, then open a new session. gatto refuses a key it does not know, and `gatto doctor` names it.

```
{
  "files": [
    { "path": "D:\\models\\my-model-Q4_K_M.gguf", "quant": "Q4_K_M", "active": true }
  ],
  "port": 1235,
  "context": 65536,
  "gpu_layers": 99
}
```

## The model

- `files`: the model's files. Exactly one has `"active": true`
- `mmproj`: the vision file, for a model that can look at pictures
- `source`: the repository and the file on Hugging Face. gatto writes it

## The server

- `port`: the port to try first
- `api_key`: a key the server asks for. gatto sends it
- `auto_serve`: `false` stops gatto from starting this model by itself
- `llama_server`: another engine, for this model only
- `device`: the name of the graphics card (serve-a-model.md)
- `extra_args`: more arguments for llama-server. A flag and its value are two entries

## Memory and speed

- `context`: the longest conversation, in tokens
- `gpu_layers`: how many layers go on the graphics card. 99 is all of them, unless the model has more
- `cache_type_k`, `cache_type_v`: how the context is stored, `q8_0` or `f16`

## The answers

- `sampling`: `temperature`, `top_p`, `top_k`, `min_p` and the other sampling fields of the server
- `seed`: a fixed number in place of a random one
- `thinking`, `default_effort`: the levels, and the saved one (thinking-and-effort.md)
- `reasoning_history`: `all` sends the earlier thinking back to the model, `none` does not
- `memory`: its `index_budget` is the number of tokens for the list of facts (memory.md)

## Other files in the folder

- `system-append.md`: text you write for this model. gatto adds it to the instructions of each session
- `tuning.txt`: notes about speed and memory. gatto does not read it
