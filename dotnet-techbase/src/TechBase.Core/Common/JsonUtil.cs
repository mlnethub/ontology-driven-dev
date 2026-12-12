using System.Text.Json;
using System.Text.Json.Nodes;

namespace TechBase.Core.Common;

public static class JsonUtil
{
    /// <summary>jsonb 列读出来是 string，也可能已经是 JsonNode；统一成 JsonNode。</summary>
    public static JsonNode? Parse(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonDocument document => JsonNode.Parse(document.RootElement.GetRawText()),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string text when !string.IsNullOrWhiteSpace(text) => JsonNode.Parse(text),
        _ => JsonSerializer.SerializeToNode(value),
    };

    public static JsonNode ToNode(object? value) => value switch
    {
        null => JsonValue.Create((string?)null)!,
        JsonNode node => node.DeepClone(),
        _ => JsonSerializer.SerializeToNode(value) ?? new JsonObject(),
    };

    /// <summary>JsonNode → 可参与表达式求值的普通字典（数字统一成 double）。</summary>
    public static Dictionary<string, object?> ToVariables(JsonNode? node)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (node is not JsonObject json)
        {
            return result;
        }

        foreach (var (key, value) in json)
        {
            result[key] = ToClrValue(value);
        }

        return result;
    }

    private static object? ToClrValue(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonArray array:
                return array.Select(ToClrValue).ToList();
            case JsonObject json:
                return json.ToDictionary(kv => kv.Key, kv => ToClrValue(kv.Value), StringComparer.Ordinal);
        }

        try
        {
            var element = node.GetValue<JsonElement>();
            return element.ValueKind switch
            {
                JsonValueKind.Number => element.GetDouble(),
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => node.ToJsonString(),
            };
        }
        catch (InvalidOperationException)
        {
            return node.ToJsonString();
        }
    }
}
