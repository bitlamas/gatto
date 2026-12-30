# Search the web

Ask for it in plain words. The model searches with `web_search` and reads a page with `web_fetch`. gatto asks you first, and the question names the providers. No provider needs an account at the start.

## The providers

gatto tries the names in `search.providers` in order, and goes to the next one if a provider fails or finds nothing. With no names in the file, the order is `firecrawl`, `parallel`, `ddg`.

- `firecrawl`, `parallel`, `exa` and `tavily`: search companies. They answer without a key, up to a limit
- `ddg`: DuckDuckGo. It has no key, and it often stops a program after a few searches
- `searxng`: a server you run

## Change the search provider

Write the names in `gatto.json`, then start gatto again. A key from a free account raises the limit of a search company:

```
"search": {
  "providers": ["tavily", "firecrawl", "ddg"],
  "tavily": { "api_key": "your-tavily-key" }
}
```

The key is in the file as plain text. `searxng` must have an address, or gatto does not start:

```
"search": {
  "providers": ["searxng"],
  "searxng": { "url": "http://127.0.0.1:8888" }
}
```

## If a search fails

- **refused** or **HTTP 429**: you reached the provider's limit. Wait, add a key, or add another provider.
- **bot-check challenge**: DuckDuckGo stopped the searches from your network for a time. Wait, or add another provider.
- **HTTP 401**: the key is wrong.
- **no readable text**: the page needs a browser to show its text. gatto reads only the page's HTML.

## What leaves this PC

The provider gets the words the model searches for. With the default order this is Firecrawl. If Firecrawl fails or finds nothing, Parallel gets them too, and then DuckDuckGo. In wild mode (wild-mode.md) and with `--yes`, gatto sends them with no question. For your words to go to one company only, write one name in `search.providers`.

A page's server gets a request from your PC. To stop searches and pages, turn the extension `web_search` off (extensions.md).
