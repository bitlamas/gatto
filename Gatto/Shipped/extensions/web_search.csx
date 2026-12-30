//web_search and web_fetch, bundled with gatto. shell-class, so they are permission-gated
//per project and always prompt. editing this file changes behaviour, not that posture.
using System.Text.RegularExpressions;
using System.Linq;
using Gatto.Core.Tools;

//shared parsers and decoders, kept as locals so the tool lambdas below capture them.
//every regex over fetched html carries a match timeout: adjacent [^>]+ runs backtrack
//polynomially, so a hostile page must cost a bounded tool error, never minutes of cpu.
var rxTimeout = TimeSpan.FromSeconds(2);
var anchorRx  = new Regex(@"<a[^>]+rel=[""']nofollow[""'][^>]+href=[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase, rxTimeout);
var snippetRx = new Regex(@"<td[^>]*class=[""']result-snippet[""'][^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase, rxTimeout);
var tagRx     = new Regex(@"<[^>]+>", RegexOptions.Singleline, rxTimeout);
//exa parts its blocks with a rule, and a page's own text can hold one too, so the next title must follow.
var exaBlockRx = new Regex(@"\n+---\n+(?=Title: )", RegexOptions.None, rxTimeout);
var exaHeadRx  = new Regex(@"\ATitle: ([^\n]*)\nURL: (\S+)", RegexOptions.None, rxTimeout);
//the statuses and the words of a refusal that an account's key answers.
var limitRx   = new Regex(@"^HTTP 4(01|02|03|29)\b|^refused: .*(limit|quota|credit|too many|\bkey\b|\bcap\b)", RegexOptions.IgnoreCase, rxTimeout);
var numEntRx  = new Regex(@"&#x?[0-9a-fA-F]+;", RegexOptions.IgnoreCase, rxTimeout);

//decode the named set (&amp; &lt; &gt; &quot; &#39;) plus numeric &#nn; and &#xnn;.
//numeric first, then the named ones, with &amp; last so an escaped "&amp;lt;" stays "&lt;".
Func<string, string> decode = s =>
{
    s = numEntRx.Replace(s, m =>
    {
        var v = m.Value;                               // "&#39;" or "&#x27;"
        var inner = v.Substring(2, v.Length - 3);
        try
        {
            int code = inner.Length > 0 && (inner[0] == 'x' || inner[0] == 'X')
                ? Convert.ToInt32(inner.Substring(1), 16)
                : int.Parse(inner);
            return char.ConvertFromUtf32(code);
        }
        catch { return v; }                            // undecodable ⇒ leave verbatim, never throw
    });
    s = s.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&#39;", "'");
    return s.Replace("&amp;", "&");
};

Func<string, string> strip = s => tagRx.Replace(s, "");
Func<string, string> clean = s => decode(strip(s)).Trim();

//a ddg-lite result href is a redirect wrapper carrying the target in a uddg param.
//unwrap to the decoded param; a plain href passes through untouched.
Func<string, string> unwrap = href =>
{
    if (href.StartsWith("//duckduckgo.com/l/?uddg="))
    {
        var m = Regex.Match(href, @"[?&]uddg=([^&]+)", RegexOptions.None, rxTimeout);
        if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);
    }
    return href;
};

//--- provider chain --------------------------------------------------------------------
//web_search walks the chain from gatto.json's core "search" section, validated at startup and
//defaulting to ["firecrawl", "parallel", "ddg"]. a provider succeeds only if it returns at least one result; a throw
//or an empty set falls through to the next one.
//cascading on empty covers rare queries and silent parse rot alike.
var searchCfg = Gatto.Config.Core("search");
var chain = new List<string> { "firecrawl", "parallel", "ddg" };
//the providers that take a key and answer without one, at a lower limit.
var keyed = new[] { "exa", "firecrawl", "parallel", "tavily" };
var keys = new Dictionary<string, string>();
string? searxngUrl = null;
if (searchCfg is { } cfg)
{
    if (cfg.TryGetProperty("providers", out var pv) && pv.ValueKind == JsonValueKind.Array)
    {
        chain.Clear();
        foreach (var p in pv.EnumerateArray()) chain.Add(p.GetString()!);
    }
    foreach (var name in keyed)
        if (cfg.TryGetProperty(name, out var section) && section.ValueKind == JsonValueKind.Object
            && section.TryGetProperty("api_key", out var k) && k.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(k.GetString()))
            keys[name] = k.GetString()!;
    if (cfg.TryGetProperty("searxng", out var sx) && sx.ValueKind == JsonValueKind.Object
        && sx.TryGetProperty("url", out var su) && su.ValueKind == JsonValueKind.String)
        searxngUrl = su.GetString()!.TrimEnd('/');
}

//long api snippets are capped so five results stay a scannable list, not a page.
Func<string, string> capSnippet = s => s.Length <= 400 ? s : s.Substring(0, 400) + "…";

//a page's own line breaks would break the numbered list, and a mark that turns the writing
//direction would turn the rest of the row, so a text is made one line without either.
Func<string, string> oneLine = s => Regex.Replace(
    Regex.Replace(s, "[\u202a-\u202e\u2066-\u2069]", "", RegexOptions.None, rxTimeout), @"\s+", " ", RegexOptions.None, rxTimeout).Trim();

//a string property, or empty when it is missing or another kind.
Func<JsonElement, string, string> str = (e, name) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

//what an answer gives as its error, a text or an object with a message.
Func<JsonElement, string> errorText = e =>
    !e.TryGetProperty("error", out var said) ? "" : said.ValueKind == JsonValueKind.String ? said.GetString()! : str(said, "message");

//a provider that refuses can answer 200, so the refusal is thrown with the first sentence it gave
//and the chain goes on, where an empty list would read as "no results".
Func<string, Exception> refused = said =>
{
    var line = oneLine(said);
    var stop = line.IndexOf(". ", StringComparison.Ordinal);
    if (stop > 0) line = line.Substring(0, stop);
    line = line.TrimEnd('.');
    if (line.Length > 160) line = line.Substring(0, 160) + "…";
    return new InvalidOperationException("refused: " + (line == "" ? "no reason given" : line));
};

//the text blocks of a tool result, joined.
Func<JsonElement, string> toolText = result =>
    result.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array
        ? string.Join("\n", parts.EnumerateArray().Select(p => str(p, "text"))) : "";

Func<string, Dictionary<string, string>> bearer = name =>
    keys.TryGetValue(name, out var key) ? new() { ["Authorization"] = "Bearer " + key } : new();

//one json-rpc tools/call. the answer is a json body or an event stream whose data lines hold it.
Func<string, string, object, Dictionary<string, string>, CancellationToken, Task<JsonElement>> callTool =
    async (url, tool, arguments, headers, ct) =>
{
    headers["Accept"] = "application/json, text/event-stream";
    var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
    var res = await Gatto.Http.FetchAsync(url, new FetchOptions(Headers: headers, PostJson: body), ct);
    var messages = res.Text.TrimStart().StartsWith("{")
        ? new List<string> { res.Text }
        : res.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split("\n\n")
            .Select(e => string.Join("\n", e.Split('\n').Where(l => l.StartsWith("data:")).Select(l => l.Substring(5))))
            .Where(d => d.Trim() != "").ToList();
    foreach (var message in messages)
    {
        JsonElement root;
        try { using var doc = JsonDocument.Parse(message); root = doc.RootElement.Clone(); }
        catch (JsonException) { continue; }   //a stream can hold a line that is no message, a ping for one
        if (root.ValueKind != JsonValueKind.Object) continue;
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) throw refused(errorText(root));
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object) continue;
        if (result.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True) throw refused(toolText(result));
        return result;
    }
    throw new InvalidOperationException("the answer holds no result");
};

//shared json-results parser: tavily and searxng both answer {"results":[{title,url,content}]}.
Func<string, int, List<(string Title, string Url, string Snippet)>> parseJsonResults = (json, count) =>
{
    var results = new List<(string, string, string)>();
    using var doc = JsonDocument.Parse(json);
    if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
        foreach (var r in arr.EnumerateArray())
        {
            if (results.Count >= count) break;
            if (str(r, "url") != "") results.Add((str(r, "title"), str(r, "url"), capSnippet(oneLine(str(r, "content")))));
        }
    return results;
};

//ddg, duckduckgo lite html, keyless. its bot-check page arrives with a 2xx status, so only
//the markers tell it apart, and it must throw rather than read as "no results".
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> ddg =
    async (query, count, ct) =>
{
    var res = await Gatto.Http.FetchAsync(
        "https://lite.duckduckgo.com/lite/?q=" + Uri.EscapeDataString(query), ct);
    var html = res.Text;
    if (html.Contains("duckduckgo.com/anomaly.js") || html.Contains("anomaly-modal"))
        throw new InvalidOperationException("bot-check challenge (this network is rate-flagged, often for a while)");

    var snippets = snippetRx.Matches(html);
    var results = new List<(string, string, string)>();
    foreach (Match a in anchorRx.Matches(html))
    {
        if (results.Count >= count) break;
        var url = unwrap(a.Groups[1].Value);
        var title = clean(a.Groups[2].Value);
        var snippet = "";
        foreach (Match s in snippets)
            if (s.Index > a.Index) { snippet = clean(s.Groups[1].Value); break; }
        results.Add((title, url, snippet));
    }
    return results;
};

//firecrawl, a json search api. a refusal under a 200 carries success false, or an error and no data.
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> firecrawl =
    async (query, count, ct) =>
{
    var body = JsonSerializer.Serialize(new { query = query, limit = count });
    var res = await Gatto.Http.FetchAsync("https://api.firecrawl.dev/v2/search",
        new FetchOptions(Headers: bearer("firecrawl"), PostJson: body), ct);
    var results = new List<(string, string, string)>();
    using var doc = JsonDocument.Parse(res.Text);
    var answered = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;
    if (doc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False
        || !answered && errorText(doc.RootElement) != "") throw refused(errorText(doc.RootElement));
    if (answered && data.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Array)
        foreach (var r in web.EnumerateArray())
        {
            if (results.Count >= count) break;
            if (str(r, "url") != "") results.Add((str(r, "title"), str(r, "url"), capSnippet(oneLine(str(r, "description")))));
        }
    return results;
};

//parallel, over json-rpc. it takes no count, so the list is cut here. an answer with words and
//no list is a refusal, since an empty search still carries its list.
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> parallel =
    async (query, count, ct) =>
{
    var result = await callTool("https://search.parallel.ai/mcp", "web_search",
        new { objective = query, search_queries = new[] { query } }, bearer("parallel"), ct);
    var results = new List<(string, string, string)>();
    if (!result.TryGetProperty("structuredContent", out var content) || content.ValueKind != JsonValueKind.Object
        || !content.TryGetProperty("results", out var rows) || rows.ValueKind != JsonValueKind.Array)
        throw refused(toolText(result));
    foreach (var r in rows.EnumerateArray())
    {
        if (results.Count >= count) break;
        if (r.ValueKind != JsonValueKind.Object) continue;
        var excerpts = r.TryGetProperty("excerpts", out var x) && x.ValueKind == JsonValueKind.Array
            ? string.Join(" ", x.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString())) : "";
        if (str(r, "url") != "") results.Add((str(r, "title"), str(r, "url"), capSnippet(oneLine(excerpts))));
    }
    return results;
};

//exa, over json-rpc. its results are one text, a block a page. a limit it reached comes back
//as an ordinary text with no address in it, and so does a search that found nothing.
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> exa =
    async (query, count, ct) =>
{
    var headers = keys.TryGetValue("exa", out var key) ? new Dictionary<string, string> { ["x-api-key"] = key } : new();
    var result = await callTool("https://mcp.exa.ai/mcp", "web_search_exa", new { query = query, numResults = count }, headers, ct);
    var text = toolText(result).Replace("\r\n", "\n").TrimStart();
    var results = new List<(string, string, string)>();
    foreach (var block in exaBlockRx.Split(text))
    {
        var head = exaHeadRx.Match(block);
        if (!head.Success) continue;
        if (results.Count >= count) break;
        var at = block.IndexOf("\nHighlights:", StringComparison.Ordinal);
        results.Add((head.Groups[1].Value.Trim(), head.Groups[2].Value.Trim(),
            at < 0 ? "" : capSnippet(oneLine(block.Substring(at + "\nHighlights:".Length)))));
    }
    if (results.Count == 0 && text != "" && !text.StartsWith("No search results found")) throw refused(text);
    return results;
};

//tavily, a json api. include_answer stays false so the model reads pages itself and
//the citation gate keeps its meaning.
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> tavily =
    async (query, count, ct) =>
{
    var body = JsonSerializer.Serialize(new { query = query, max_results = count, include_answer = false });
    var res = await Gatto.Http.FetchAsync(
        "https://api.tavily.com/search",
        new FetchOptions(
            Headers: keys.ContainsKey("tavily") ? bearer("tavily") : new() { ["X-Tavily-Access-Mode"] = "keyless" },
            PostJson: body),
        ct);
    return parseJsonResults(res.Text, count);
};

//searxng, self-hosted metasearch over get json. the instance must list json under
//search.formats in its settings.yml.
//its origin is the one config-blessed ssrf exemption.
Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>> searxng =
    async (query, count, ct) =>
{
    var res = await Gatto.Http.FetchAsync(
        searxngUrl + "/search?q=" + Uri.EscapeDataString(query) + "&format=json", ct);
    return parseJsonResults(res.Text, count);
};

var providers = new Dictionary<string, Func<string, int, CancellationToken, Task<List<(string Title, string Url, string Snippet)>>>>
{
    ["ddg"] = ddg,
    ["exa"] = exa,
    ["firecrawl"] = firecrawl,
    ["parallel"] = parallel,
    ["searxng"] = searxng,
    ["tavily"] = tavily,
};

Gatto.Register(
    "web_search",
    "Search the web. Returns a numbered list of results (title, URL, snippet). Follow up with web_fetch to read a promising page.",
    """
    {"type":"object","properties":{"query":{"type":"string","description":"The search query."},"count":{"type":"integer","description":"How many results to return (default 5, max 10)."}},"required":["query"]}
    """,
    async (args, ctx, ct) =>
    {
        if (!args.TryGetProperty("query", out var qEl) || qEl.ValueKind != JsonValueKind.String)
            throw new ArgumentException("missing required parameter: query");
        var query = qEl.GetString();

        var count = 5;
        if (args.TryGetProperty("count", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out var n))
            count = n;
        if (count < 1) count = 1;
        if (count > 10) count = 10;                    // clamp, never error

        var failures = new List<string>();
        var threw = false;
        foreach (var name in chain)
        {
            List<(string Title, string Url, string Snippet)> results;
            try { results = await providers[name](query, count, ct); }
            catch (Exception ex)
            {
                threw = true;
                //the key is named only where one would help, a network that is down needs no account.
                var hint = !keyed.Contains(name) ? ""
                    : keys.ContainsKey(name) ? (ex.Message.StartsWith("HTTP 401") ? $" (check search.{name}.api_key)" : "")
                    : limitRx.IsMatch(ex.Message) ? $" (no key: a free account's key raises the limit, search.{name}.api_key)" : "";
                failures.Add($"{name}: {ex.Message}{hint}");
                continue;
            }
            if (results.Count == 0) { failures.Add($"{name}: no results returned"); continue; }

            var blocks = new List<string>();
            foreach (var (title, url, snippet) in results)
                blocks.Add($"{blocks.Count + 1}. {oneLine(title)}\n   {oneLine(url)}\n   {oneLine(snippet)}");
            var text = string.Join("\n", blocks);
            //search-only ledger entry: carries the result urls so a later cited but unopened
            //url resolves as unread, not fabricated.
            Gatto.Ledger.RecordFetch(query, text, searchOnly: true);
            return new ToolResult(text, Gloss: $"{blocks.Count} result{(blocks.Count == 1 ? "" : "s")} · {name}");
        }

        if (!threw)
            return new ToolResult($"no results for '{query}'");
        throw new InvalidOperationException(
            "web_search failed — " + string.Join("; ", failures)
            + ". Try web_fetch on a site you already know, or configure another provider in gatto.json (search.providers).");
    });

Gatto.Register(
    "web_fetch",
    "Fetch a URL and return its readable text (HTML converted to text; links become [text](url)). Use after web_search to read a promising page.",
    """
    {"type":"object","properties":{"url":{"type":"string","description":"The URL to fetch."}},"required":["url"]}
    """,
    async (args, ctx, ct) =>
    {
        if (!args.TryGetProperty("url", out var uEl) || uEl.ValueKind != JsonValueKind.String)
            throw new ArgumentException("missing required parameter: url");
        var url = uEl.GetString();

        var res = await Gatto.Http.FetchAsync(url, ct);   // ledger recording comes free from the guarded fetch
        var s = res.Text;

        s = Regex.Replace(s, @"<script[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, rxTimeout);
        s = Regex.Replace(s, @"<style[^>]*>.*?</style>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase, rxTimeout);
        s = Regex.Replace(s, @"<a[^>]+href=""([^""]*)""[^>]*>(.*?)</a>",
            m => "[" + m.Groups[2].Value + "](" + m.Groups[1].Value + ")",
            RegexOptions.Singleline | RegexOptions.IgnoreCase, rxTimeout);
        s = strip(s);
        s = decode(s);
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        s = Regex.Replace(s, @"\n{3,}", "\n\n", RegexOptions.None, rxTimeout);
        s = s.Trim();
        if (s.Length == 0)                             // a page drawn by script alone leaves nothing, and a size would show text the model never got
            return new ToolResult($"no readable text: {res.FinalUrl} holds nothing once its scripts, styles and tags are removed", Gloss: "no readable text");

        const int cap = 64 * 1024;                     // 64 KB of UTF-16 chars
        var truncated = s.Length > cap;
        if (truncated)
            s = s.Substring(0, cap) + "\n[truncated at 64 KB]";

        var kb = Math.Max(1, (s.Length + 1023) / 1024);
        return new ToolResult(s, Gloss: $"{kb} KB text{(truncated ? " (truncated)" : "")}");
    });