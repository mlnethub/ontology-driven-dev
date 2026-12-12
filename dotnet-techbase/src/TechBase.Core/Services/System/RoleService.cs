using Supabase.Postgrest.Interfaces;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using CountType = Supabase.Postgrest.Constants.CountType;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using QueryFilter = Supabase.Postgrest.QueryFilter;

namespace TechBase.Core.Services.System;

/// <summary>新增角色入参。PermissionIds / ResourceIds 为 null 时不建关联。</summary>
public sealed record RoleCreateInput(
    string Name,
    string Code,
    long? ParentId,
    string? Description,
    int? Status,
    IReadOnlyList<long>? PermissionIds,
    IReadOnlyList<long>? ResourceIds);

/// <summary>更新角色入参：null 字段不动；关联数组非 null 才整体替换。</summary>
public sealed record RoleUpdateInput(
    string? Name,
    long? ParentId,
    string? Description,
    int? Status,
    IReadOnlyList<long>? PermissionIds,
    IReadOnlyList<long>? ResourceIds);

/// <summary>角色列表行：permissions / resources 是关联 id 列表。</summary>
public sealed record RoleListItem(
    long Id,
    string Name,
    string Code,
    long ParentId,
    string? Description,
    short Status,
    List<long> Permissions,
    List<long> Resources);

/// <summary>
/// 角色管理。读走 PostgREST（typed model + 过滤器），写走 SQL 函数 + RPC：
/// 角色主体与两组关联的原子性由 techbase.fn_role_* 保证（见 migrations/003）。
/// </summary>
public static class RoleService
{
    private const string RoleColumns = "id,name,code,parent_id,description,status";

    /// <summary>角色列表（分页 + 关键字），permissions / resources 一次批量取回。</summary>
    public static async Task<PageResult<RoleListItem>> ListAsync(
        TenantData data,
        int page,
        int size,
        string? keyword,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize) = SystemHelpers.NormalizePaging(page, size);
        var trimmed = keyword?.Trim();
        var orFilters = string.IsNullOrEmpty(trimmed)
            ? null
            : new List<IPostgrestQueryFilter>
            {
                new QueryFilter("name", Operator.ILike, $"*{trimmed}*"),
                new QueryFilter("code", Operator.ILike, $"*{trimmed}*"),
            };

        IPostgrestTable<SysRoleRow> Apply(IPostgrestTable<SysRoleRow> table)
            => orFilters is null ? table : table.Or(orFilters);

        var total = await Apply(data.Table<SysRoleRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var roles = await Apply(data.Table<SysRoleRow>())
            .Select(RoleColumns)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset((normalizedPage - 1) * normalizedSize)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var roleIds = roles.Models.Select(r => r.Id).ToList();
        var permissionsByRole = await LoadPermissionLinksAsync(data, roleIds, cancellationToken).ConfigureAwait(false);
        var resourcesByRole = await LoadResourceLinksAsync(data, roleIds, cancellationToken).ConfigureAwait(false);

        var list = roles.Models
            .Select(role => new RoleListItem(
                role.Id,
                role.Name,
                role.Code,
                role.ParentId,
                role.Description,
                role.Status,
                permissionsByRole.TryGetValue(role.Id, out var permissions) ? permissions : [],
                resourcesByRole.TryGetValue(role.Id, out var resources) ? resources : []))
            .ToList();

        return new PageResult<RoleListItem>(list, total, normalizedPage, normalizedSize);
    }

    /// <summary>新增角色：编码租户内唯一。</summary>
    public static Task<long> CreateAsync(
        TenantData data,
        RoleCreateInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new BusinessException("角色名称不能为空");
        }

        if (string.IsNullOrWhiteSpace(input.Code))
        {
            throw new BusinessException("角色编码不能为空");
        }

        return data.ScalarAsync<long>("fn_role_create", new Dictionary<string, object?>
        {
            ["p_name"] = input.Name.Trim(),
            ["p_code"] = input.Code.Trim(),
            ["p_parent_id"] = input.ParentId ?? 0L,
            ["p_description"] = input.Description,
            ["p_status"] = input.Status is null ? null : SystemHelpers.ToSmallInt(input.Status.Value, "状态"),
            ["p_permission_ids"] = input.PermissionIds?.Distinct().ToArray(),
            ["p_resource_ids"] = input.ResourceIds?.Distinct().ToArray(),
        });
    }

    /// <summary>更新角色：null 字段不动；关联数组非 null 才整体替换。</summary>
    public static Task<long> UpdateAsync(
        TenantData data,
        long id,
        RoleUpdateInput input,
        CancellationToken cancellationToken = default)
        => data.ScalarAsync<long>("fn_role_update", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_name"] = input.Name?.Trim(),
            ["p_parent_id"] = input.ParentId,
            ["p_description"] = input.Description,
            ["p_status"] = input.Status is null ? null : SystemHelpers.ToSmallInt(input.Status.Value, "状态"),
            ["p_permission_ids"] = input.PermissionIds?.Distinct().ToArray(),
            ["p_resource_ids"] = input.ResourceIds?.Distinct().ToArray(),
        });

    /// <summary>删除角色：admin 角色禁止删除；先清三张关联表再删主体（同一函数内原子）。</summary>
    public static Task DeleteAsync(TenantData data, long id, CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_role_delete", new Dictionary<string, object?> { ["p_id"] = id });

    /// <summary>整体替换角色的权限关联。</summary>
    public static Task AssignPermissionsAsync(
        TenantData data,
        long id,
        IReadOnlyList<long> permissionIds,
        CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_role_assign_permissions", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_permission_ids"] = permissionIds.Distinct().ToArray(),
        });

    /// <summary>整体替换角色的资源关联。</summary>
    public static Task AssignResourcesAsync(
        TenantData data,
        long id,
        IReadOnlyList<long> resourceIds,
        CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_role_assign_resources", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_resource_ids"] = resourceIds.Distinct().ToArray(),
        });

    private static async Task<Dictionary<long, List<long>>> LoadPermissionLinksAsync(
        TenantData data,
        IReadOnlyList<long> roleIds,
        CancellationToken cancellationToken)
    {
        var links = new Dictionary<long, List<long>>();
        if (roleIds.Count == 0)
        {
            return links;
        }

        var rows = await data.Table<SysRolePermissionRow>()
            .Select("role_id,permission_id")
            .Filter("role_id", Operator.In, roleIds)
            .Order("role_id", Ordering.Ascending, NullPosition.First)
            .Order("permission_id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows.Models)
        {
            if (!links.TryGetValue(row.RoleId, out var list))
            {
                list = [];
                links[row.RoleId] = list;
            }

            list.Add(row.PermissionId);
        }

        return links;
    }

    private static async Task<Dictionary<long, List<long>>> LoadResourceLinksAsync(
        TenantData data,
        IReadOnlyList<long> roleIds,
        CancellationToken cancellationToken)
    {
        var links = new Dictionary<long, List<long>>();
        if (roleIds.Count == 0)
        {
            return links;
        }

        var rows = await data.Table<SysRoleResourceRow>()
            .Select("role_id,resource_id")
            .Filter("role_id", Operator.In, roleIds)
            .Order("role_id", Ordering.Ascending, NullPosition.First)
            .Order("resource_id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows.Models)
        {
            if (!links.TryGetValue(row.RoleId, out var list))
            {
                list = [];
                links[row.RoleId] = list;
            }

            list.Add(row.ResourceId);
        }

        return links;
    }
}
