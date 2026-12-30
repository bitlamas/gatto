# Settings: models and search

These keys of `~\.gatto\gatto.json` say which model runs and where. To change the model you start with, you do not need the file: press `d` on it in `/model` (switch-model.md). For examples, see other servers (other-servers.md) and search the web (search-the-web.md).

- `endpoints` (object; home): every place gatto can talk to a model. each key names one endpoint.
- `endpoints.<name>.base_url` (string; home): the server address, an absolute http or https url. only the endpoint named local may omit it.
- `endpoints.<name>.key_env` (string; home): name of the environment variable holding the api key. gatto reads the variable, never the key itself.
- `endpoints.<name>.context` (integer; home): context window in tokens for this endpoint, used when the server does not report its own.
- `endpoints.<name>.thinking` (object; home): per level request fields for a model that exposes reasoning effort. each value is an object or null.
- `endpoints.<name>.models` (array of string; home): the model names this endpoint offers. /model lists them, a launch with no -m and no saved default takes the first, and a model outside the list is refused.
- `default_endpoint` (string; home): which endpoint gatto opens on. a key under endpoints, or the name of an endpoint an extension contributes; checked at launch.
- `defaults` (object; home): what was chosen per endpoint. each key names an endpoint; an entry for an endpoint that no longer exists is ignored.
- `defaults.<name>.model` (string or null; home): the model a launch on this endpoint takes when -m and the role name none.
- `defaults.<name>.effort` (object; home): the effort saved per model on this endpoint, a level name per model id.
- `llama_server` (string; home): path to the llama-server executable that gatto serve starts.
- `search` (object; home): which providers web_search uses, and their settings. listing tavily requires search.tavily.api_key, and listing searxng requires search.searxng.url, or gatto refuses to start.
- `search.providers` (array of ddg | tavily | searxng, default ["ddg"]; home): the provider chain, tried in order. a provider succeeds when it returns at least one result.
- `search.tavily` (object; home): settings for the tavily provider.
- `search.tavily.api_key` (string; home): your tavily api key, stored in this file as text.
- `search.searxng` (object; home): settings for a searxng instance.
- `search.searxng.url` (string; home): the instance address, an absolute http or https url.
- `weights_root` (string; home): the folder new model files are fetched into, and the folder gatto scans for gguf files that have no model profile yet.

Port, context and sampling belong to one model and are in its profile (model-profile.md).
