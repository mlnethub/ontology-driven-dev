using TechBase.Data.Models;
using TechBase.Shared;

namespace TechBase.Core.Services.System;

/// <summary>
/// 「系统管理」四个服务（用户 / 角色 / 权限 / 资源）共用的纯逻辑 helper：
/// 分页钳制、关键字通配、资源树构建、字段校验。
/// 全部是无 IO 的纯函数，可直接单测。
/// </summary>
public static class SystemHelpers
{
    /// <summary>分页默认值（API 层未传 page / size 时用它）。</summary>
    public const int DefaultPage = 1;

    /// <summary>分页默认条数。</summary>
    public const int DefaultSize = 10;

    /// <summary>单页最小条数。</summary>
    public const int MinSize = 1;

    /// <summary>单页最大条数（超出即钳制，SQLite 版没有上限）。</summary>
    public const int MaxSize = 200;

    /// <summary>
    /// 分页钳制：page 最小 1；size 落在 [1, 200]。
    /// 与 Python 版差异：Python 不钳制 size，这里防止 size=0 / size=100000 打到库上。
    /// </summary>
    public static (int Page, int Size) NormalizePaging(int page, int size)
    {
        var normalizedPage = page < DefaultPage ? DefaultPage : page;
        var normalizedSize = size < MinSize
            ? MinSize
            : size > MaxSize ? MaxSize : size;
        return (normalizedPage, normalizedSize);
    }

    /// <summary>
    /// 关键字 → ILIKE 通配串（%kw%）。
    /// 空关键字返回空串；查询里用「@kw = ''」短路，等价于不过滤。
    /// PostgreSQL 的 LIKE 区分大小写，必须用 ILIKE 才能对齐 SQLite LIKE 的行为。
    /// </summary>
    public static string BuildKeywordPattern(string? keyword)
        => string.IsNullOrWhiteSpace(keyword) ? string.Empty : $"%{keyword.Trim()}%";

    /// <summary>
    /// 资源树构建：parent_id = 0（或父节点不存在）的行作为根，其余挂到父节点的 children 下。
    /// 保持入参顺序（调用方按 sort_order, id 排序），因此父节点先于子节点出现也不会错位。
    /// </summary>
    public static List<Dictionary<string, object?>> BuildResourceTree(
        IReadOnlyList<Dictionary<string, object?>> rows)
    {
        var nodes = new Dictionary<long, Dictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
        {
            var id = Convert.ToInt64(row["id"]);
            var node = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase)
            {
                ["children"] = new List<Dictionary<string, object?>>(),
            };
            nodes[id] = node;
        }

        var roots = new List<Dictionary<string, object?>>();
        foreach (var row in rows)
        {
            var id = Convert.ToInt64(row["id"]);
            var node = nodes[id];
            var parentId = Convert.ToInt64(row["parent_id"]);

            if (parentId != 0 && nodes.TryGetValue(parentId, out var parent) && !CreatesCycle(nodes, parentId, id))
            {
                ((List<Dictionary<string, object?>>)parent["children"]!).Add(node);
            }
            else
            {
                roots.Add(node);
            }
        }

        return roots;
    }

    /// <summary>
    /// 资源行 → 端点返回形状（列名与历史 SQL 的 select 列表一致）。
    /// typed model 只是读的时候用，返回给前端的字典键保持不变。
    /// </summary>
    public static Dictionary<string, object?> ProjectResource(SysResourceRow row)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = row.Id,
            ["parent_id"] = row.ParentId,
            ["name"] = row.Name,
            ["code"] = row.Code,
            ["permission_code"] = row.PermissionCode,
            ["type"] = row.Type,
            ["path"] = row.Path,
            ["component"] = row.Component,
            ["icon"] = row.Icon,
            ["http_method"] = row.HttpMethod,
            ["sort_order"] = row.SortOrder,
            ["status"] = row.Status,
        };

    /// <summary>
    /// 资源树构建（typed model 入参）：先投影成字典再走同一条组树逻辑，
    /// 保证「树」与「扁平列表」的字段完全一致。
    /// </summary>
    public static List<Dictionary<string, object?>> BuildResourceTree(IReadOnlyList<SysResourceRow> rows)
        => BuildResourceTree(rows.Select(ProjectResource).ToList());

    /// <summary>
    /// CUSTOM 数据范围必须给出 abac_condition（与 Python 版一致）。
    /// </summary>
    public static void EnsureAbacCondition(string? dataScope, string? abacCondition)
    {
        if (string.Equals(dataScope, "CUSTOM", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(abacCondition))
        {
            throw new BusinessException("CUSTOM 数据范围必须填写 abac_condition");
        }
    }

    /// <summary>状态列在库里是 smallint，入参是 int，这里做范围校验后转换。</summary>
    public static short ToSmallInt(int value, string fieldName)
    {
        if (value < short.MinValue || value > short.MaxValue)
        {
            throw new BusinessException($"{fieldName} 超出取值范围");
        }

        return (short)value;
    }

    /// <summary>父链上出现自身即成环；成环时该节点按根处理，避免序列化时无限递归。</summary>
    private static bool CreatesCycle(
        IReadOnlyDictionary<long, Dictionary<string, object?>> nodes,
        long parentId,
        long childId)
    {
        var visited = new HashSet<long>();
        var current = parentId;
        while (current != 0 && nodes.TryGetValue(current, out var node))
        {
            if (current == childId)
            {
                return true;
            }

            if (!visited.Add(current))
            {
                return true;
            }

            current = Convert.ToInt64(node["parent_id"]);
        }

        return false;
    }
}
