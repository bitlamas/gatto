namespace Gatto.Core.Home;

//the one thing core does to an extension's context block: a cap, cut on whole lines from the end
public static class ContextBlocks
{
    public const int Cap = 4000;

    //the count line a model reads at the end of a cut block, a statement of what was done and never an order
    public static string DroppedLine(int lines) => lines == 1
        ? "[1 line was dropped from the end of this block]"
        : $"[{lines} lines were dropped from the end of this block]";

    //null for no block. over the cap, the longest run of whole lines from the start that fits with the count line under it
    public static string? Capped(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length <= Cap) return text;
        //the line ends at the end go first, or the empty piece after the last one counts as a dropped line
        var body = text.TrimEnd('\r', '\n');
        if (body.Length <= Cap) return body;
        var total = body.Count(c => c == '\n') + 1;
        var (cut, dropped, kept) = (-1, total, 0);
        //walked from the start and never past the cap, so a whole file handed over costs one pass
        for (var end = body.IndexOf('\n'); end >= 0 && end < Cap; end = body.IndexOf('\n', end + 1))
        {
            kept++;
            if (end + 1 + DroppedLine(total - kept).Length <= Cap) (cut, dropped) = (end, total - kept);
        }
        return cut < 0 ? DroppedLine(total) : body[..cut] + "\n" + DroppedLine(dropped);
    }
}
