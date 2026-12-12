using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Interfaces;
using TechBase.Core.Common;
using TechBase.Core.Flow;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using CountType = Supabase.Postgrest.Constants.CountType;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using QueryFilter = Supabase.Postgrest.QueryFilter;

namespace TechBase.Core.Services;

public sealed record FlowDefinitionInput(
    string? Code,
    string? Name,
    string? FlowType,
    string? TriggerType,
    string? TriggerBehavior,
    string? Description,
    JsonNode? NodeGraph);

/// <summary>
/// 流程定义 / 实例 / 任务管理（对齐 techbase 的 flow_service.py）。
/// 读走 PostgREST（typed model + 视图 + 过滤器），写走 SQL 函数 + RPC。
/// </summary>
public static class FlowService
{
    /// <summary>定义列表的列集（与旧实现 select 列表一致）。</summary>
    private static readonly string[] DefinitionListColumns =
    [
        "id", "code", "name", "flow_type", "trigger_type", "trigger_behavior",
        "description", "version", "status", "created_at", "updated_at",
    ];

    public static async Task<PageResult<Dictionary<string, object?>>> ListDefinitionsAsync(
        TenantData data,
        int page,
        int size,
        string? keyword,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);
        var trimmed = keyword?.Trim();
        var orFilters = string.IsNullOrEmpty(trimmed)
            ? null
            : new List<IPostgrestQueryFilter>
            {
                new QueryFilter("name", Operator.ILike, $"*{trimmed}*"),
                new QueryFilter("code", Operator.ILike, $"*{trimmed}*"),
            };

        IPostgrestTable<FlowDefinitionRow> Apply(IPostgrestTable<FlowDefinitionRow> table)
            => orFilters is null ? table : table.Or(orFilters);

        var total = await Apply(data.Table<FlowDefinitionRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<FlowDefinitionRow>())
            .Select(string.Join(",", DefinitionListColumns))
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models
            .Select(row => RowMapper.ToRow(row, DefinitionListColumns))
            .ToList();

        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static async Task<Dictionary<string, object?>> GetDefinitionAsync(
        TenantData data,
        long id,
        CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<FlowDefinitionRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var definition = rows.Models.FirstOrDefault()
                         ?? throw new BusinessException("流程定义不存在", ErrorCodes.NotFound);
        return RowMapper.ToRow(definition);
    }

    public static async Task<JsonNode?> GetGraphAsync(TenantData data, long id, CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<FlowDefinitionRow>()
            .Select("node_graph")
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var definition = rows.Models.FirstOrDefault()
                         ?? throw new BusinessException("流程定义不存在", ErrorCodes.NotFound);
        return JsonUtil.Parse(definition.NodeGraph);
    }

    public static Task<long> CreateDefinitionAsync(
        TenantData data,
        FlowDefinitionInput input,
        UserContext user,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.Name))
        {
            throw new BusinessException("流程编码与名称为必填项");
        }

        return data.ScalarAsync<long>("fn_flow_definition_create", new Dictionary<string, object?>
        {
            ["p_code"] = input.Code.Trim(),
            ["p_name"] = input.Name.Trim(),
            ["p_flow_type"] = input.FlowType ?? "APPROVAL",
            ["p_trigger_type"] = input.TriggerType ?? "MANUAL",
            ["p_trigger_behavior"] = input.TriggerBehavior,
            ["p_description"] = input.Description,
            ["p_node_graph"] = input.NodeGraph ?? new JsonObject { ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() },
            ["p_user_id"] = user.UserId,
        });
    }

    public static async Task<long> UpdateDefinitionAsync(
        TenantData data,
        long id,
        FlowDefinitionInput input,
        CancellationToken cancellationToken = default)
    {
        // 先按旧口径回业务错误（NOT_FOUND / 已发布不可编辑），库里再校验一次
        var current = await data.Table<FlowDefinitionRow>()
            .Select("id,status")
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var definition = current.Models.FirstOrDefault()
                         ?? throw new BusinessException("流程定义不存在", ErrorCodes.NotFound);

        if (definition.Status == 1)
        {
            throw new BusinessException("已发布流程不可直接编辑");
        }

        return await data.ScalarAsync<long>("fn_flow_definition_update", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_name"] = input.Name,
            ["p_flow_type"] = input.FlowType,
            ["p_trigger_type"] = input.TriggerType,
            ["p_trigger_behavior"] = input.TriggerBehavior,
            ["p_description"] = input.Description,
            ["p_node_graph"] = input.NodeGraph,
        }).ConfigureAwait(false);
    }

    public static async Task PublishDefinitionAsync(TenantData data, long id, CancellationToken cancellationToken = default)
    {
        var definition = await GetDefinitionAsync(data, id, cancellationToken).ConfigureAwait(false);
        ValidateGraph(definition["node_graph"]);

        await data.ExecuteAsync("fn_flow_definition_publish", new Dictionary<string, object?> { ["p_id"] = id })
            .ConfigureAwait(false);
    }

    public static async Task<PageResult<Dictionary<string, object?>>> ListInstancesAsync(
        TenantData data,
        int page,
        int size,
        string? status,
        string? keyword,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);

        IPostgrestTable<FlowInstanceViewRow> Apply(IPostgrestTable<FlowInstanceViewRow> table)
        {
            if (!string.IsNullOrWhiteSpace(status))
            {
                table = table.Filter("status", Operator.Equals, status);
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                table = table.Filter("business_key", Operator.ILike, $"*{keyword}*");
            }

            return table;
        }

        var total = await Apply(data.Table<FlowInstanceViewRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<FlowInstanceViewRow>())
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    public static async Task<Dictionary<string, object?>> GetInstanceAsync(
        TenantData data,
        long id,
        CancellationToken cancellationToken = default)
    {
        var instanceRows = await data.Table<FlowInstanceRow>()
            .Filter("id", Operator.Equals, id)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var instance = instanceRows.Models.FirstOrDefault()
                       ?? throw new BusinessException("流程实例不存在", ErrorCodes.NotFound);

        var row = RowMapper.ToRow(instance);
        row["business_object_refs"] = JsonUtil.Parse(instance.BusinessObjectRefs);
        row["current_activity_ids"] = JsonUtil.Parse(instance.CurrentActivityIds);
        row["variables"] = JsonUtil.Parse(instance.Variables);

        var definitionRows = await data.Table<FlowDefinitionRow>()
            .Select("id,name,code,node_graph")
            .Filter("id", Operator.Equals, instance.DefId)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var definition = definitionRows.Models.FirstOrDefault();
        row["definition"] = definition is null
            ? null
            : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = definition.Id,
                ["name"] = definition.Name,
                ["code"] = definition.Code,
                ["node_graph"] = JsonUtil.Parse(definition.NodeGraph),
            };

        var tasks = await data.Table<FlowTaskRow>()
            .Filter("instance_id", Operator.Equals, id)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);
        row["tasks"] = tasks.Models.Select(task => RowMapper.ToRow(task)).ToList();

        var history = await data.Table<FlowHistoryRow>()
            .Filter("instance_id", Operator.Equals, id)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);
        row["history"] = history.Models.Select(item => RowMapper.ToRow(item)).ToList();

        return row;
    }

    public static async Task<PageResult<Dictionary<string, object?>>> ListTasksAsync(
        TenantData data,
        int page,
        int size,
        string? status,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize, offset) = Paging.Normalize(page, size);

        IPostgrestTable<FlowTaskViewRow> Apply(IPostgrestTable<FlowTaskViewRow> table)
            => string.IsNullOrWhiteSpace(status) ? table : table.Filter("status", Operator.Equals, status);

        var total = await Apply(data.Table<FlowTaskViewRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var rows = await Apply(data.Table<FlowTaskViewRow>())
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset(offset)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var list = rows.Models.Select(row => RowMapper.ToRow(row)).ToList();
        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    private static void ValidateGraph(object? nodeGraph)
    {
        var graph = FlowGraph.Parse(nodeGraph);
        if (!graph.Nodes.Any(n => FlowGraph.Str(n, "type") == "start"))
        {
            throw new BusinessException("流程图校验失败：缺少开始节点");
        }

        if (!graph.Nodes.Any(n => FlowGraph.Str(n, "type") == "end"))
        {
            throw new BusinessException("流程图校验失败：缺少结束节点");
        }

        var ids = graph.Nodes.Select(n => FlowGraph.Str(n, "id")).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var edge in graph.Edges)
        {
            var source = FlowGraph.Str(edge, "source");
            var target = FlowGraph.Str(edge, "target");
            if (source is null || target is null || !ids.Contains(source) || !ids.Contains(target))
            {
                throw new BusinessException($"流程图校验失败：连线 {source} → {target} 引用了不存在的节点");
            }
        }
    }
}

/// <summary>
/// typed model → 与旧 Npgsql 行字典同形的 Dictionary：键 = 列名，jsonb 列转成 JsonNode。
/// columns 传空表示取模型全部列（视图 / select * 的场景）；传了就只取这些列。
/// </summary>
internal static class RowMapper
{
    public static Dictionary<string, object?> ToRow<T>(T model, params string[] columns)
        where T : class
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in typeof(T).GetProperties())
        {
            var column = property.GetCustomAttribute<ColumnAttribute>()?.ColumnName;
            if (string.IsNullOrEmpty(column))
            {
                continue;
            }

            if (columns.Length > 0 && !columns.Contains(column, StringComparer.Ordinal))
            {
                continue;
            }

            var value = property.GetValue(model);
            row[column] = value is JsonElement element
                ? element.ValueKind == JsonValueKind.Undefined ? null : JsonUtil.Parse(element)
                : value;
        }

        return row;
    }
}

/// <summary>元数据接口：数据字典 / 客户状态 / M3 规则。</summary>
public static class MetaService
{
    private static readonly string[] CustomerStatuses =
        ["草稿", "待客户经理审批", "待部门总经理审批", "已通过", "已驳回"];

    public static Dictionary<string, List<Dictionary<string, object?>>> Dictionaries(OntologyRegistry registry)
    {
        var result = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var dictionary in registry.DataDictionaries.Values)
        {
            foreach (var type in dictionary.Types)
            {
                result[type.TypeCode] = type.Items
                    .Where(item => item.Enabled)
                    .OrderBy(item => item.SortOrder)
                    .Select(item => new Dictionary<string, object?>
                    {
                        ["code"] = item.Code,
                        ["label"] = item.Label,
                    })
                    .ToList();
            }
        }

        return result;
    }

    public static IReadOnlyList<string> CustomerStatus() => CustomerStatuses;

    public static List<Dictionary<string, object?>> Rules(OntologyRegistry registry)
        => registry.Rules.Values.Select(rule => new Dictionary<string, object?>
        {
            ["id"] = rule.Id,
            ["name"] = rule.Name,
            ["description"] = rule.Description,
            ["expression"] = rule.Expression,
            ["rule_type"] = rule.RuleType,
            ["input_params"] = rule.InputParams.Select(p => new Dictionary<string, object?>
            {
                ["name"] = p.Name,
                ["type"] = p.Type,
                ["sourceField"] = p.SourceField,
            }).ToList(),
        }).ToList();
}
