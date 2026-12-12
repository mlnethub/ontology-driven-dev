using System.Text.Json.Nodes;
using TechBase.Core.Common;
using TechBase.Core.Ontology;

namespace TechBase.Core.Capabilities;

/// <summary>把查询结果转成渲染协议（table / chart）。列的中文标签来自本体注册表。</summary>
public static class RenderHelper
{
    public static CapabilityResult Table(
        IReadOnlyList<Dictionary<string, object?>> rows,
        OntologyRegistry registry,
        string? summary = null)
    {
        var labels = BuildLabels(registry);
        var columns = new JsonArray();
        var keys = rows.Count > 0 ? rows[0].Keys.ToList() : [];
        foreach (var key in keys)
        {
            columns.Add(new JsonObject
            {
                ["key"] = key,
                ["label"] = labels.TryGetValue(key, out var label) ? label : key,
            });
        }

        var jsonRows = new JsonArray();
        foreach (var row in rows)
        {
            var json = new JsonObject();
            foreach (var (key, value) in row)
            {
                json[key] = JsonUtil.ToNode(value);
            }

            jsonRows.Add(json);
        }

        return CapabilityResult.Table(columns, jsonRows, rows.Count, summary ?? $"共 {rows.Count} 行");
    }

    /// <summary>图表：第一列为类别轴，其余数值列各成一个序列；饼图取第一列 + 第二列数值。</summary>
    public static CapabilityResult Chart(
        string chartType,
        string title,
        IReadOnlyList<Dictionary<string, object?>> rows,
        OntologyRegistry registry)
    {
        var labels = BuildLabels(registry);
        if (rows.Count == 0)
        {
            return CapabilityResult.Text("查询结果为空，无法生成图表。");
        }

        var keys = rows[0].Keys.ToList();
        if (keys.Count < 2)
        {
            return CapabilityResult.Text("查询结果至少需要两列才能生成图表。");
        }

        var categoryKey = keys[0];
        var categories = new JsonArray();
        foreach (var row in rows)
        {
            categories.Add(JsonUtil.ToNode(row[categoryKey]));
        }

        var series = new JsonArray();
        var valueKeys = chartType == "pie" ? keys.Skip(1).Take(1) : keys.Skip(1);
        foreach (var key in valueKeys)
        {
            var data = new JsonArray();
            foreach (var row in rows)
            {
                data.Add(JsonUtil.ToNode(ToNumber(row[key])));
            }

            series.Add(new JsonObject
            {
                ["name"] = labels.TryGetValue(key, out var label) ? label : key,
                ["data"] = data,
            });
        }

        return CapabilityResult.Chart(chartType, title, categories, series, $"{title}（{rows.Count} 项）");
    }

    private static double ToNumber(object? value) => value switch
    {
        null => 0d,
        double d => d,
        decimal m => (double)m,
        long l => l,
        int i => i,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0d,
    };

    private static Dictionary<string, string> BuildLabels(OntologyRegistry registry)
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in registry.ReadableTables.Values)
        {
            foreach (var column in table.Columns)
            {
                labels[column.Name] = column.Label;
            }
        }

        return labels;
    }
}
