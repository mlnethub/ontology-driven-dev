using Supabase.Postgrest.Interfaces;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using CountType = Supabase.Postgrest.Constants.CountType;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using QueryFilter = Supabase.Postgrest.QueryFilter;

namespace TechBase.Core.Services.System;

/// <summary>新增用户入参。密码缺省 123456；RoleIds 为 null 时不建角色关联。</summary>
public sealed record UserCreateInput(
    string Username,
    string? Password,
    string? RealName,
    string? Email,
    string? Phone,
    string? ActorType,
    long? DepartmentId,
    int? Status,
    IReadOnlyList<long>? RoleIds);

/// <summary>更新用户入参：null 表示该字段不动（RoleIds 为 null 时同样不换角色关联）。</summary>
public sealed record UserUpdateInput(
    string? RealName,
    string? Email,
    string? Phone,
    string? ActorType,
    long? DepartmentId,
    int? Status,
    IReadOnlyList<long>? RoleIds);

/// <summary>
/// 用户管理。读走 PostgREST（typed model + 过滤器），写走 SQL 函数 + RPC：
/// 用户主体与角色关联的原子性由 techbase.fn_user_* 保证（见 migrations/004）。
/// 租户边界由 RLS + techbase.current_tenant_id() 兜底，写入的 tenant_id 一律由函数取，
/// 不从入参传。
/// </summary>
public static class UserService
{
    private const string UserColumns =
        "id,username,real_name,email,phone,actor_type,department_id,status,created_at";

    /// <summary>用户列表（分页 + 关键字），roles 一次批量取回，不做 N+1。</summary>
    public static async Task<PageResult<Dictionary<string, object?>>> ListAsync(
        TenantData data,
        int page,
        int size,
        string? keyword,
        CancellationToken cancellationToken = default)
    {
        var (normalizedPage, normalizedSize) = SystemHelpers.NormalizePaging(page, size);
        var trimmed = keyword?.Trim();

        // 关键字过滤：username / phone / real_name。ILIKE 对齐 SQLite LIKE 的不区分大小写。
        var orFilters = string.IsNullOrEmpty(trimmed)
            ? null
            : new List<IPostgrestQueryFilter>
            {
                new QueryFilter("username", Operator.ILike, $"*{trimmed}*"),
                new QueryFilter("phone", Operator.ILike, $"*{trimmed}*"),
                new QueryFilter("real_name", Operator.ILike, $"*{trimmed}*"),
            };

        IPostgrestTable<SysUserRow> Apply(IPostgrestTable<SysUserRow> table)
            => orFilters is null ? table : table.Or(orFilters);

        var total = await Apply(data.Table<SysUserRow>())
            .Count(CountType.Exact, cancellationToken)
            .ConfigureAwait(false);

        var users = await Apply(data.Table<SysUserRow>())
            .Select(UserColumns)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Limit(normalizedSize)
            .Offset((normalizedPage - 1) * normalizedSize)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var userIds = users.Models.Select(user => user.Id).ToArray();
        var rolesByUser = await LoadRolesAsync(data, userIds, cancellationToken).ConfigureAwait(false);

        var list = new List<Dictionary<string, object?>>(users.Models.Count);
        foreach (var user in users.Models)
        {
            list.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = user.Id,
                ["username"] = user.Username,
                ["real_name"] = user.RealName,
                ["email"] = user.Email,
                ["phone"] = user.Phone,
                ["actor_type"] = user.ActorType,
                ["department_id"] = user.DepartmentId,
                ["status"] = user.Status,
                ["created_at"] = user.CreatedAt,
                ["roles"] = rolesByUser.TryGetValue(user.Id, out var userRoles)
                    ? userRoles
                    : new List<Dictionary<string, object?>>(),
            });
        }

        return new PageResult<Dictionary<string, object?>>(list, total, normalizedPage, normalizedSize);
    }

    /// <summary>角色下拉项（启用中的角色），与 Python 的 list_role_options 一致。</summary>
    public static async Task<List<Dictionary<string, object?>>> RoleOptionsAsync(
        TenantData data,
        CancellationToken cancellationToken = default)
    {
        var roles = await data.Table<SysRoleRow>()
            .Select("id,name,code")
            .Filter("status", Operator.Equals, 1)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return roles.Models
            .Select(role => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = role.Id,
                ["name"] = role.Name,
                ["code"] = role.Code,
            })
            .ToList();
    }

    /// <summary>新增用户：用户名租户内唯一；密码缺省 123456（PBKDF2 哈希）。</summary>
    public static async Task<long> CreateAsync(
        TenantData data,
        UserCreateInput input,
        CancellationToken cancellationToken = default)
    {
        var username = string.IsNullOrWhiteSpace(input.Username) ? string.Empty : input.Username.Trim();
        if (username.Length == 0)
        {
            throw new BusinessException("用户名不能为空");
        }

        var rawPassword = string.IsNullOrEmpty(input.Password) ? "123456" : input.Password;
        var passwordHash = PasswordHasher.Hash(rawPassword);
        var actorType = string.IsNullOrWhiteSpace(input.ActorType) ? "HUMAN" : input.ActorType.Trim();
        var status = input.Status is null ? (short)1 : SystemHelpers.ToSmallInt(input.Status.Value, "状态");

        // 查重 / 关联写入都在函数里：主体与角色关联必须原子。
        return await data.ScalarAsync<long>("fn_user_create", new Dictionary<string, object?>
        {
            ["p_username"] = username,
            ["p_password_hash"] = passwordHash,
            ["p_real_name"] = input.RealName,
            ["p_email"] = input.Email,
            ["p_phone"] = input.Phone,
            ["p_actor_type"] = actorType,
            ["p_department_id"] = input.DepartmentId,
            ["p_status"] = status,
            ["p_role_ids"] = input.RoleIds?.Distinct().ToArray(),
        }).ConfigureAwait(false);
    }

    /// <summary>更新用户：null 字段不动；RoleIds 非 null 才整体替换角色关联。</summary>
    public static Task<long> UpdateAsync(
        TenantData data,
        long id,
        UserUpdateInput input,
        CancellationToken cancellationToken = default)
        => data.ScalarAsync<long>("fn_user_update", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_real_name"] = input.RealName,
            ["p_email"] = input.Email,
            ["p_phone"] = input.Phone,
            ["p_actor_type"] = input.ActorType,
            ["p_department_id"] = input.DepartmentId,
            ["p_status"] = input.Status is null ? null : SystemHelpers.ToSmallInt(input.Status.Value, "状态"),
            ["p_role_ids"] = input.RoleIds?.Distinct().ToArray(),
        });

    /// <summary>删除用户：admin 账号禁止删除；先清角色关联再删主体。</summary>
    public static Task DeleteAsync(TenantData data, long id, CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_user_delete", new Dictionary<string, object?> { ["p_id"] = id });

    /// <summary>整体替换用户的角色关联。</summary>
    public static Task AssignRolesAsync(
        TenantData data,
        long id,
        IReadOnlyList<long> roleIds,
        CancellationToken cancellationToken = default)
        => data.ExecuteAsync("fn_user_assign_roles", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_role_ids"] = roleIds.Distinct().ToArray(),
        });

    /// <summary>重置密码。</summary>
    public static Task ResetPasswordAsync(
        TenantData data,
        long id,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new BusinessException("新密码不能为空");
        }

        return data.ExecuteAsync("fn_user_reset_password", new Dictionary<string, object?>
        {
            ["p_id"] = id,
            ["p_password_hash"] = PasswordHasher.Hash(password),
        });
    }

    /// <summary>一次批量取回这些用户的角色，避免逐行查询。</summary>
    private static async Task<Dictionary<long, List<Dictionary<string, object?>>>> LoadRolesAsync(
        TenantData data,
        long[] userIds,
        CancellationToken cancellationToken)
    {
        var rolesByUser = new Dictionary<long, List<Dictionary<string, object?>>>();
        if (userIds.Length == 0)
        {
            return rolesByUser;
        }

        var links = await data.Table<SysUserRoleRow>()
            .Select("user_id,role_id")
            .Filter("user_id", Operator.In, userIds)
            .Order("user_id", Ordering.Ascending, NullPosition.First)
            .Order("role_id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var roleIds = links.Models.Select(link => link.RoleId).Distinct().ToArray();
        if (roleIds.Length == 0)
        {
            return rolesByUser;
        }

        var roles = await data.Table<SysRoleRow>()
            .Select("id,name,code")
            .Filter("id", Operator.In, roleIds)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var roleById = roles.Models.ToDictionary(role => role.Id, role => role);

        foreach (var link in links.Models)
        {
            if (!roleById.TryGetValue(link.RoleId, out var role))
            {
                continue;
            }

            if (!rolesByUser.TryGetValue(link.UserId, out var list))
            {
                list = [];
                rolesByUser[link.UserId] = list;
            }

            list.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = role.Id,
                ["name"] = role.Name,
                ["code"] = role.Code,
            });
        }

        return rolesByUser;
    }
}
