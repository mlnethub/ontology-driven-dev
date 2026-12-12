using System.Text;
using YamlDotNet.Serialization;

namespace TechBase.Core.Ontology;

/// <summary>
/// YAML 读取与导航。七模型 YAML 混用 snake_case（model_type / data_dictionaries）
/// 与 camelCase（behaviorType / targetAggregate / roleId），所以不做命名约定映射，
/// 统一反序列化成「字典 + 列表 + 标量」再手工取字段。
/// </summary>
public static class Yaml
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .Build();

    public static IDictionary<string, object?> LoadFile(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        return Map(Normalize(Deserializer.Deserialize<object>(reader)));
    }

    public static object? Normalize(object? node) => node switch
    {
        IDictionary<object, object> map => map.ToDictionary(
            kv => kv.Key?.ToString() ?? string.Empty,
            kv => Normalize(kv.Value),
            StringComparer.OrdinalIgnoreCase),
        IList<object> list => list.Select(Normalize).ToList(),
        _ => node,
    };

    public static IDictionary<string, object?> Map(object? node)
        => node as IDictionary<string, object?> ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<object?> Items(object? node)
        => node as IReadOnlyList<object?> ?? [];
}

public static class YamlExtensions
{
    public static object? Get(this IDictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value) ? value : null;

    public static string? Str(this IDictionary<string, object?> map, string key)
        => map.Get(key)?.ToString();

    public static string Str(this IDictionary<string, object?> map, string key, string fallback)
        => map.Str(key) ?? fallback;

    public static bool Bool(this IDictionary<string, object?> map, string key, bool fallback = false)
        => map.Get(key) switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => fallback,
        };

    public static int Int(this IDictionary<string, object?> map, string key, int fallback = 0)
        => map.Get(key) switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => fallback,
        };

    public static IDictionary<string, object?> Child(this IDictionary<string, object?> map, string key)
        => Yaml.Map(map.Get(key));

    public static IReadOnlyList<IDictionary<string, object?>> Children(this IDictionary<string, object?> map, string key)
        => Yaml.Items(map.Get(key)).Select(Yaml.Map).ToList();

    public static IReadOnlyList<string> Strings(this IDictionary<string, object?> map, string key)
        => Yaml.Items(map.Get(key))
            .Where(item => item is not null)
            .Select(item => item!.ToString() ?? string.Empty)
            .ToList();

    /// <summary>驼峰/帕斯卡 → 下划线（customerNo → customer_no）。</summary>
    public static string ToSnakeCase(this string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }
}
