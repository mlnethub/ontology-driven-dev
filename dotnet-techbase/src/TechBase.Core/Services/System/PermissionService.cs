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

/// <summary>新增权限入参。DataScope 缺省 ALL；CUSTOM 时 AbacCondition 必填。</summary>
public sealed record PermissionCreateInput(
    string Code,
    string Name,
    string TargetType,
    string TargetRef,
    string? DataScope,
    string? AbacCondition,
    int? Status);

/// <summary>更新权限入参：null 字段不动；编码不可改。</summary>
public sealed record PermissionUpdateInput(
    string? Name,
    string? TargetType,
    string? TargetRef,
    string? DataScope,
    string? AbacCondition,
    int? Status);

/// <summary>
/// 权限管理。读走 PostgREST（typed model + 过滤器），写走 SQL 函数 + RPC：
/// 权限主体与角色关联的原子性由 techbase.fn_permission_* 保证（见 migrations/004）。
/// data_scope / abac_condition / target_type / target_ref 只存不用：查询里不参与过滤。
/// </summary>
public static class PermissionService
{
    private const string PermissionColumns =
        "id,code,name,target_type,target_ref,data_scope,abac_condition,status";

    /// <summary>权限列表（分页 + 关键字）。</summary>
    public static async Task<PageResult<Dictionary<string, object?>>> ListAsync(
        TenantData data,
        int page,
        int size,
        string? keyword,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize) = SystemHelpers.NormalizePaging(page, size);
        var trimmed = keyword?.Trim();

        // 关键字过滤：code / name
        var orFilters = string.IsNullOrEmpty(trimmed)
            ? null
            : new List<IPostgrestQueryFilter>
            {
                new QueryFilter("code", Operator.ILike, $"*{trimmed}*"),
                new QueryFilter("name", Operator.ILike, $"*{trimmed}*"),
            };

        IPostgrestTable<SysPermissionRow> Apply(IPostgrestTable<SysPermissionRow> table)
            => orFilters is null ? table : table.Or(orFilters);

        var total = await Apply(data.Table<SysPermissionRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var permissions = await Apply(data.Table<SysPermissionRow>())
            .Select(PermissionColumns)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset((normalizedPage - 1) * normalizedSize)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return new PageResult<Dictionary<string, object?>>(
            permissions.Models.Select(Project).ToList(),
            total,
            normalizedPage,
            normalizedSize);
    }

    /// <summary>全部启用中的权限（不分页），与 Python 的 list_all 一致。</summary>
    public static async Task<List<Dictionary<string, object?>>> AllAsync(
        TenantData data,
        CancellationToken cancellationToken = default)
    {
        var permissions = await data.Table<SysPermissionRow>()
            .Select(PermissionColumns)
            .Filter("status", Operator.Equals, 1)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return permissions.Models.Select(Project).ToList();
    }

    /// <summary>新增权限：编码租户内唯一；CUSTOM 数据范围必须给 abac_condition。</summary>
    public static async Task<long> CreateAsync(
        TenantData data,
        PermissionCreateInput input,
        CancellationToken cancellationToken = default)
    {
        var code = string.IsNullOrWhiteSpace(input.Code) ? string.Empty : input.Code.Trim();
        if (code.Length == 0)
        {
            throw new BusinessException("权限编码不能为空");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? string.Empty : input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException("权限名称不能为空");
        }

        var targetType = string.IsNullOrWhiteSpace(input.TargetType) ? string.Empty : input.TargetType.Trim();
        if (targetType.Length == 0)
        {
            throw new BusinessException("目标类型不能为空");
        }

        var targetRef = string.IsNullOrWhiteSpace(input.TargetRef) ? string.Empty : input.TargetRef.Trim();
        if (targetRef.Length == 0)
        {
            throw new BusinessException("目标引用不能为空");
        }

        var dataScope = string.IsNullOrWhiteSpace(input.DataScope) ? "ALL" : input.DataScope.Trim();
        SystemHelpers.EnsureAbacCondition(dataScope, input.AbacCondition);

        var status = input.Status is null ? (short)1 : SystemHelpers.ToSmallInt(input.Status.Value, "状态");

        return await data.ScalarAsync<long>("fn_permission_create", new Dictionary<string, object?>
        {
            ["p_code"] = code,
            ["p_name"] = name,
            ["p_target_type"] = targetType,
            ["p_target_ref"] = targetRef,
            ["p_data_scope"] = dataScope,
            ["p_abac_condition"] = input.AbacCondition,
            ["p_status"] = status,
        }).ConfigureAwait(false);
    }

    /// <summary>更新权限：null 字段不动；生效后的数据范围是 CUSTOM 时仍要求 abac_condition 非空。</summary>
    public static Task<long> UpdateAsync(
        TenantData data,
        long id,
        PermissionUpdateInput input,
        CancellationToken cancellationToken = default)
        => data.ScalarAsync<long>("fn_permission_update", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_name"] = input.Name,
            ["p_target_type"] = input.TargetType,
            ["p_target_ref"] = input.TargetRef,
            ["p_data_scope"] = input.DataScope,
            ["p_abac_condition"] = input.AbacCondition,
            ["p_status"] = input.Status is null ? null : SystemHelpers.ToSmallInt(input.Status.Value, "状态"),
        });

    /// <summary>删除权限：先清角色关联再删主体。</summary>
    public static Task DeleteAsync(TenantData data, long id, CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_permission_delete", new Dictionary<string, object?> { ["p_id"] = id });

    private static Dictionary<string, object?> Project(SysPermissionRow row)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = row.Id,
            ["code"] = row.Code,
            ["name"] = row.Name,
            ["target_type"] = row.TargetType,
            ["target_ref"] = row.TargetRef,
            ["data_scope"] = row.DataScope,
            ["abac_condition"] = row.AbacCondition,
            ["status"] = row.Status,
        };
}
