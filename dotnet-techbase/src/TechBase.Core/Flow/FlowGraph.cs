using System.Globalization;
using System.Text.Json.Nodes;
using TechBase.Core.Common;

namespace TechBase.Core.Flow;

/// <summary>流程定义 node_graph 的只读视图（nodes + edges）。</summary>
public sealed class FlowGraph
{
    private readonly List<JsonObject> _nodes;
    private readonly List<JsonObject> _edges;

    private FlowGraph(List<JsonObject> nodes, List<JsonObject> edges)
    {
        _nodes = nodes;
        _edges = edges;
    }

    public IReadOnlyList<JsonObject> Nodes => _nodes;

    public IReadOnlyList<JsonObject> Edges => _edges;

    public static FlowGraph Parse(object? nodeGraph)
    {
        var root = JsonUtil.Parse(nodeGraph) as JsonObject;
        var nodes = (root?["nodes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var edges = (root?["edges"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        return new FlowGraph(nodes, edges);
    }

    public JsonObject? Node(string? id)
        => id is null ? null : _nodes.FirstOrDefault(n => Str(n, "id") == id);

    public List<JsonObject> Outgoing(string id)
        => _edges.Where(e => Str(e, "source") == id).ToList();

    public static string? Str(JsonObject node, string key)
    {
        var value = node[key];
        if (value is null)
        {
            return null;
        }

        if (value is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<string>(out var text))
            {
                return text;
            }

            if (jsonValue.TryGetValue<bool>(out var flag))
            {
                return flag ? "true" : "false";
            }

            if (jsonValue.TryGetValue<double>(out var number))
            {
                return number.ToString(CultureInfo.InvariantCulture);
            }
        }

        return value.ToJsonString();
    }
}
