using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Ordering = Supabase.Postgrest.Constants.Ordering;

namespace TechBase.Core.Services.System;

/// <summary>新增资源入参。ParentId 缺省 0（根）；SortOrder 缺省 0；Status 缺省 1。</summary>
public sealed record ResourceCreateInput(
    string Code,
    string Name,
    string Type,
    long? ParentId,
    string? PermissionCode,
    string? Path,
    string? Component,
    string? Icon,
    string? HttpMethod,
    int? SortOrder,
    int? Status);

/// <summary>更新资源入参：null 字段不动；编码不可改。</summary>
public sealed record ResourceUpdateInput(
    long? ParentId,
    string? Name,
    string? PermissionCode,
    string? Type,
    string? Path,
    string? Component,
    string? Icon,
    string? HttpMethod,
    int? SortOrder,
    int? Status);

/// <summary>
/// 资源管理。读走 PostgREST（typed model + 过滤器），写走 SQL 函数 + RPC：
/// 资源主体、其一层子节点与角色资源关联的原子性由 techbase.fn_resource_* 保证
/// （见 migrations/004）。
/// 树与列表都含全部 status（不过滤停用），与 Python 版一致。
/// </summary>
public static class ResourceService
{
    private const string Columns =
        "id,parent_id,name,code,permission_code,type,path,component,icon,http_method,sort_order,status";

    /// <summary>资源树：顶层是 parent_id = 0 的节点（或父节点不存在的孤儿节点），子节点挂 children。</summary>
    public static async Task<List<Dictionary<string, object?>>> TreeAsync(
        TenantData data,
        CancellationToken cancellationToken = default)
    {
        var rows = await LoadRowsAsync(data, cancellationToken).ConfigureAwait(false);
        return SystemHelpers.BuildResourceTree(rows);
    }

    /// <summary>资源扁平列表，按 sort_order, id 排序。</summary>
    public static async Task<List<Dictionary<string, object?>>> ListAsync(
        TenantData data,
        CancellationToken cancellationToken = default)
    {
        var rows = await LoadRowsAsync(data, cancellationToken).ConfigureAwait(false);
        return rows.Select(SystemHelpers.ProjectResource).ToList();
    }

    /// <summary>新增资源：编码租户内唯一；MENU 必须有 path，BUTTON / API 必须有 permission_code。</summary>
    public static async Task<long> CreateAsync(
        TenantData data,
        ResourceCreateInput input,
        CancellationToken cancellationToken = default)
    {
        var code = string.IsNullOrWhiteSpace(input.Code) ? string.Empty : input.Code.Trim();
        if (code.Length == 0)
        {
            throw new BusinessException("资源编码不能为空");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? string.Empty : input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException("资源名称不能为空");
        }

        var type = string.IsNullOrWhiteSpace(input.Type) ? string.Empty : input.Type.Trim();
        if (type.Length == 0)
        {
            throw new BusinessException("资源类型不能为空");
        }

        if (string.Equals(type, "MENU", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(input.Path))
        {
            throw new BusinessException("MENU 必须配置 path");
        }

        if ((string.Equals(type, "BUTTON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "API", StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(input.PermissionCode))
        {
            throw new BusinessException("BUTTON/API 必须配置 permission_code");
        }

        var parentId = input.ParentId ?? 0L;
        var sortOrder = input.SortOrder ?? 0;
        var status = input.Status is null ? (short)1 : SystemHelpers.ToSmallInt(input.Status.Value, "状态");

        return await data.ScalarAsync<long>("fn_resource_create", new Dictionary<string, object?>
        {
            ["p_code"] = code,
            ["p_name"] = name,
            ["p_type"] = type,
            ["p_parent_id"] = parentId,
            ["p_permission_code"] = input.PermissionCode,
            ["p_path"] = input.Path,
            ["p_component"] = input.Component,
            ["p_icon"] = input.Icon,
            ["p_http_method"] = input.HttpMethod,
            ["p_sort_order"] = sortOrder,
            ["p_status"] = status,
        }).ConfigureAwait(false);
    }

    /// <summary>更新资源：null 字段不动。</summary>
    public static Task<long> UpdateAsync(
        TenantData data,
        long id,
        ResourceUpdateInput input,
        CancellationToken cancellationToken = default)
        => data.ScalarAsync<long>("fn_resource_update", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_parent_id"] = input.ParentId,
            ["p_name"] = input.Name,
            ["p_permission_code"] = input.PermissionCode,
            ["p_type"] = input.Type,
            ["p_path"] = input.Path,
            ["p_component"] = input.Component,
            ["p_icon"] = input.Icon,
            ["p_http_method"] = input.HttpMethod,
            ["p_sort_order"] = input.SortOrder,
            ["p_status"] = input.Status is null ? null : SystemHelpers.ToSmallInt(input.Status.Value, "状态"),
        });

    /// <summary>删除资源：连同直接子级（一层，不递归）一起删，并清掉角色资源关联。</summary>
    public static Task DeleteAsync(TenantData data, long id, CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_resource_delete", new Dictionary<string, object?> { ["p_id"] = id });

    private static async Task<List<SysResourceRow>> LoadRowsAsync(
        TenantData data,
        CancellationToken cancellationToken)
    {
        var rows = await data.Table<SysResourceRow>()
            .Select(Columns)
            .Order("sort_order", Ordering.Ascending, NullPosition.First)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return rows.Models.ToList();
    }
}
