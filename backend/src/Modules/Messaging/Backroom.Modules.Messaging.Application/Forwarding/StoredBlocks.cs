using System.Text.Json;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>Stored blocks (JSON validated when they were written) as the maps and lists of plain values a live event carries.</summary>
internal static class StoredBlocks
{
    private const int MaxDepth = 16;

    public static IReadOnlyList<object> ToLive(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array ? (List<object>)Convert(document.RootElement, 0) : [];
    }

    private static object Convert(JsonElement element, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidOperationException("The stored blocks are nested deeper than the schema allows.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                var list = new List<object>(element.GetArrayLength());
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(Convert(item, depth + 1));
                }

                return list;
            case JsonValueKind.Object:
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    map[property.Name] = Convert(property.Value, depth + 1);
                }

                return map;
            case JsonValueKind.String:
                return element.GetString()!;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return element.GetInt64();
            default:
                throw new InvalidOperationException("The stored blocks hold a value the schema does not allow.");
        }
    }
}
