using System.Text;
using System.Text.Json;

namespace Gatto.Core.Client;

//the one place outside the responses wire that reads the stored items, so the reasoning policy holds no knowledge of their format
public static class OutputItems
{
    //the items with every reasoning element removed, each kept element written back as its own raw text so its bytes never change
    public static string? WithoutReasoning(string? items)
    {
        if (items is null) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(items); }
        catch (JsonException) { return items; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;
            var kept = new StringBuilder("[");
            var first = true;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var t)
                    && t.ValueKind == JsonValueKind.String && t.GetString() == "reasoning") continue;
                if (!first) kept.Append(',');
                kept.Append(item.GetRawText());
                first = false;
            }
            return kept.Append(']').ToString();
        }
    }
}
