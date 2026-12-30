# Other servers and hosted models

gatto can use LM Studio, Ollama, your own llama.cpp server or a hosted model. Each is an **endpoint** in `gatto.json`. It must offer the OpenAI chat interface with streaming and tool calls.

⚠ With a hosted model, your messages and the files the model reads go to that company (privacy.md).

## Your own server, on this PC or another one

1. Start the server and load a model in it. On another PC, the server must accept connections from your network.
2. Run `gatto setup`. On the engine screen, choose **Use a server you start yourself**.
3. gatto looks for a server on this PC. If it finds none, or if yours is on another PC, type the address, for example `http://127.0.0.1:8080`. For another PC, write its name or its IP address in place of `127.0.0.1`. Start with `http://` and leave `/v1` off.

gatto then uses this server by default. gatto does not start it, stop it or change its model. Do that in the server's own program. If gatto cannot read the server's context, it asks you for one.

## A hosted model with a key

Put the key in an environment variable. Then add the endpoint to `gatto.json`, with the name of the variable and never the key:

```
"endpoints": {
  "local": {},
  "my_cloud": {
    "base_url": "https://api.example.com",
    "key_env": "MY_CLOUD_KEY",
    "context": 200000,
    "models": ["large-model", "small-model"]
  }
}
```

Leave `/v1` off the address, because gatto adds `/v1/chat/completions` to it.

## Use an endpoint

- `gatto -e my_cloud`: this start only
- `default_endpoint` in `gatto.json`: each start
- `/model` lists the names in `models`. With no `-m` and no default, gatto takes the first one

To go back to the models gatto serves, use `gatto -e local`.

## A hosted model with a login

An extension can add an endpoint that you log in to in the browser (extension-repositories.md).

- `/login`: log in again. `/logout`: log out and forget the login

## How much is left

`/usage` shows how much of your allowance is left and what the session cost, for a model with a login or with a key. It shows only what the provider reports.
