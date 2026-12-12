using System.Text.Json;
using System.Text.Json.Serialization;

namespace TechBase.Shared;

public static class JsonDefaults
{
    /// <summary>前后端契约是下划线命名（customer_name / role_ids / created_at）。</summary>
    public static JsonSerializerOptions Snake { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static JsonSerializerOptions SnakeIndented { get; } = new(Snake) { WriteIndented = true };
}
