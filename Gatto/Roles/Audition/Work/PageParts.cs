using System.Net;
using System.Text.RegularExpressions;

namespace Gatto.Roles.Audition.Work;

//what the pages of the work audition share: the look, the policy that loads nothing, and the one way a value gets into a page
internal static partial class PageParts
{
    private const string Policy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'";

    private const string Style = """
        *{box-sizing:border-box;margin:0;padding:0}
        :root{--ink:#1C1C1C;--grey:#6E6E6E;--line:#E4E4E4;--orange:#FA7908}
        html{font-size:17px}
        body{background:#fff;color:var(--ink);font-family:"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;line-height:1.65;padding:5rem 1.5rem 3rem;overflow-wrap:anywhere}
        .page{max-width:46rem;margin:0 auto}
        h1{font-size:2.4rem;font-weight:600;line-height:1.15;letter-spacing:-.02em}
        .lede{font-size:1.15rem;margin-top:.9rem;color:#333}
        .facts{display:flex;flex-wrap:wrap;gap:.3rem 2rem;margin:1.4rem 0 3.5rem;font-size:.8rem;color:var(--grey)}
        .facts b{color:var(--ink);font-weight:600}
        h2{font-size:1.3rem;font-weight:600;margin:3.6rem 0 .9rem;display:flex;align-items:center;gap:.6rem}
        h2::before{content:"";width:6px;height:6px;background:var(--orange);flex:none}
        h3{font-size:.85rem;font-weight:600;color:var(--grey);margin:1.5rem 0 .4rem}
        a{color:inherit;text-decoration-color:var(--orange);text-underline-offset:3px}
        .box{border:1px solid var(--line);padding:1.2rem 1.3rem 1rem;position:relative;margin:2.4rem 0 1.6rem}
        table{width:100%;border-collapse:collapse;font-size:.85rem;font-variant-numeric:tabular-nums}
        th{text-align:left;font-weight:600;color:var(--grey);padding:.4rem .8rem .4rem 0}
        td{padding:.45rem .8rem .45rem 0;border-top:1px solid var(--line);vertical-align:top}
        th,td:first-child{white-space:nowrap}
        .num{text-align:right;white-space:nowrap;padding-right:0}
        .count{margin-top:.9rem;font-size:.85rem;color:var(--grey)}
        .says{font-size:.85rem;margin-top:.9rem}
        .says div{display:grid;grid-template-columns:9rem 1fr;gap:1rem;padding:.2rem 0}
        .says dt{color:var(--grey)}
        .pair{display:grid;grid-template-columns:1fr 1fr;gap:1rem;margin:1.2rem 0}
        .pair>div{border:1px solid var(--line);padding:1rem 1.1rem;min-width:0}
        .pair>div:first-child{border-top:3px solid var(--orange)}
        .pair h3{margin:0 0 .4rem}
        pre{font-family:"Cascadia Mono",Consolas,monospace;font-size:.78rem;line-height:1.6;white-space:pre-wrap;max-height:22rem;overflow:auto}
        .note{border-left:3px solid var(--orange);padding:.2rem 0 .2rem 1rem;margin:1.2rem 0}
        ul{list-style:none;font-size:.9rem}
        li{padding:.45rem 0;border-bottom:1px solid var(--line)}
        li span{color:var(--grey)}
        li pre{margin-top:.3rem}
        .walkway{position:relative;border-bottom:1px solid var(--line);padding:0 9.5rem 1rem 0;min-height:6rem}
        .walkway p+p{margin-top:.9rem}
        .cat{position:absolute;image-rendering:pixelated;pointer-events:none;width:136px}
        .cat.perch{right:-11px;top:-58px}
        .cat.hat{width:151px;right:-11px;top:-70px}
        .cat.walk{right:.5rem;bottom:0}
        .rule{position:relative;border-bottom:1px solid var(--line);height:24px;margin:3.2rem 0 -1.6rem}
        .rule .cat{width:40px;right:1.5rem;bottom:0;image-rendering:auto}
        .figures{position:relative;border-bottom:1px solid var(--line);padding-bottom:.9rem;margin-bottom:1.2rem}
        .figures .cat{width:auto;right:1.5rem;bottom:0}
        footer{margin-top:4rem;font-size:.78rem;color:var(--grey)}
        @media(max-width:52rem){.pair,.says div{grid-template-columns:1fr;gap:0 1rem}.pair{gap:1rem}}
        @media print{body{padding:0}.box,table,.pair{break-inside:avoid}pre{max-height:none}}
        """;

    public static string Page(string title, string body) => $"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="{Policy}">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{Safe(title)}</title>
        <style>
        {Style}
        </style></head><body><div class="page">
        {body}
        </div></body></html>

        """.ReplaceLineEndings("\n");

    public static string Cat(string pose, string address) => $"""<img class="cat {pose}" alt="" src="{address}">""";

    //every value goes through here. a whole path holds the name of the user's own folder, and a page is made to be shown
    public static string Safe(string? text, string? scratch = null)
    {
        var shown = text ?? "";
        if (scratch is { Length: > 0 })
        {
            var root = string.Join(@"[\\/]+", scratch.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));
            shown = Regex.Replace(shown, root + @"(?<task>[\\/]+[^\\/\s]+[\\/]+work\b)?", m => m.Groups["task"].Success ? "." : "<scratch>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return WebUtility.HtmlEncode(Profile().Replace(shown, "~"));
    }

    //a user's folder as Windows, a JSON text or a POSIX shell writes it. a name with a space is one only where the path goes on
    [GeneratedRegex("""(?:\b[a-z]:|/[a-z])[\\/]+users[\\/]+(?:[^\\/:*?"<>|\r\n]{1,64}(?=[\\/])|[^\\/:*?"<>|\s]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Profile();
}
