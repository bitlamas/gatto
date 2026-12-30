# Search the web

Ask for it in plain words. The model searches with `web_search` and reads a page with `web_fetch`. gatto asks you first. The default provider is DuckDuckGo, which needs no account.

## Change the search provider

Write the provider in `gatto.json`. gatto tries the names in `search.providers` in order, and goes to the next one if a provider fails or finds nothing.

Tavily, with your own key:

```
"search": {
  "providers": ["tavily", "ddg"],
  "tavily": { "api_key": "your-tavily-key" }
}
```

SearXNG, on a server you run:

```
"search": {
  "providers": ["searxng"],
  "searxng": { "url": "http://127.0.0.1:8888" }
}
```

Then start gatto again. `ddg`, `tavily` and `searxng` are the only names. gatto does not start if `tavily` has no key or `searxng` has no address. The key is in the file as plain text.

## If a search fails

- **bot-check challenge**: DuckDuckGo stopped the searches from your network for a time. Wait, or add another provider.
- **HTTP 401** from Tavily: the key is wrong.
- **no readable text**: the page needs a browser to show its text. gatto reads only the page's HTML.

## What leaves this PC

The provider gets the words the model searches for. A page's server gets a request from your PC. To stop both, turn the extension `web_search` off (extensions.md).
