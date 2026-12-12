using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supabase.Postgrest.Interfaces;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using Operator = Supabase.Postgrest.Constants.Operator;

namespace TechBase.Core.Security;

public sealed record TenantInfo(Guid Id, string Code, string Name, string? OrgAlias, string AppRole);

public sealed record TenantResolution(
    bool Ok,
    Guid? TenantId,
    string? TenantAlias,
    string? EffectiveClaimsJson,
    string? Error,
    IReadOnlyList<TenantInfo> Candidates);

/// <summary>
/// 身份 → 租户 → 本地用户/权限。
/// 租户解析与自动建档走管理连接（绕过 RLS，因为此时成员投影可能还不存在，
/// current_tenant_id() 会返回 NULL）；用户与权限读取走业务数据会话（受 RLS 约束）。
/// </summary>
public sealed class IdentityService(
    DbSessionFactory factory,
    IOptions<AppOptions> appOptions,
    ILogger<IdentityService> logger)
{
    private readonly AppOptions _app = appOptions.Value;

    public async Task<IReadOnlyList<TenantInfo>> ListTenantsAsync(string subject, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);
        return await ListMembershipsAsync(db, subject, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TenantResolution> ResolveTenantAsync(
        string subject,
        string? username,
        string? email,
        string? realName,
        string claimsJson,
        string? tenantAlias,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.OpenAdminAsync(cancellationToken).ConfigureAwait(false);

        var memberships = await ListMembershipsAsync(db, subject, cancellationToken).ConfigureAwait(false);
        var orgIds = ExtractOrgIds(claimsJson);
        var hasOrgClaim = orgIds.Count > 0;

        // 有 organization claim 时，只认「映射到这些 Org 的租户」，绝不因为有成员关系就放行
        var candidates = new List<TenantInfo>();
        foreach (var membership in memberships)
        {
            if (!hasOrgClaim || await BelongsToOrgAsync(db, membership, orgIds, cancellationToken).ConfigureAwait(false))
            {
                candidates.Add(membership);
            }
        }

        if (!string.IsNullOrWhiteSpace(tenantAlias))
        {
            var selected = candidates.FirstOrDefault(m =>
                string.Equals(m.OrgAlias, tenantAlias, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Code, tenantAlias, StringComparison.OrdinalIgnoreCase));

            if (selected is null)
            {
                return Fail(
                    $"不是租户「{tenantAlias}」的成员，或 alias 拼错。",
                    memberships);
            }

            return Ok(db, subject, selected, claimsJson, cancellationToken);
        }

        if (candidates.Count == 1)
        {
            return Ok(db, subject, candidates[0], claimsJson, cancellationToken);
        }

        if (candidates.Count > 1)
        {
            return new TenantResolution(
                false,
                null,
                null,
                null,
                $"当前用户属于 {candidates.Count} 个租户，必须显式指定 {_app.TenantHeader} 请求头。可选值："
                + string.Join("、", candidates.Select(c => c.OrgAlias ?? c.Code)),
                candidates);
        }

        // 没有成员投影：只在「Organization 已映射到租户 + 允许自动建档」时补建
        if (_app.AutoProvisionMembers && hasOrgClaim)
        {
            var tenant = await FindTenantByOrgAsync(db, orgIds, cancellationToken).ConfigureAwait(false);
            if (tenant is null)
            {
                return Fail(
                    "当前用户所属的 Keycloak Organization 尚未映射到任何租户，请先执行 seed-tenant。",
                    memberships);
            }

            await ProvisionAsync(db, subject, username, email, realName, tenant.Value, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("自动建档：subject={Subject} tenant={Tenant}", subject, tenant.Value.Code);
            var created = (await ListMembershipsAsync(db, subject, cancellationToken).ConfigureAwait(false))
                .First(m => m.Id == tenant.Value.Id);
            return Ok(db, subject, created, claimsJson, cancellationToken);
        }

        return Fail("当前用户在本地没有任何租户成员投影（tenant_members 为空）。", memberships);
    }

    /// <summary>
    /// 在业务会话内加载本地用户与权限码：用户档案走 PostgREST 表查询，
    /// 角色链递归 + 权限聚合走 techbase.fn_user_permissions（RLS 之外再按租户显式限一次）。
    /// </summary>
    public async Task<UserContext> LoadUserAsync(
        TenantData data,
        RequestIdentity identity,
        CancellationToken cancellationToken = default)
    {
        var users = await data.Table<SysUserRow>()
            .Select("id,username,real_name,actor_type")
            .Filter("subject", Operator.Equals, identity.Subject)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var row = users.Models.FirstOrDefault();
        if (row is null)
        {
            // 成员投影在但 sys_user 缺失（例如手工同步只写了 tenant_members）：按用户名兜底
            users = await data.Table<SysUserRow>()
                .Select("id,username,real_name,actor_type")
                .Filter("username", Operator.Equals, identity.Username ?? identity.Subject)
                .Limit(1)
                .Get(cancellationToken)
                .ConfigureAwait(false);
            row = users.Models.FirstOrDefault();
        }

        if (row is null)
        {
            throw new BusinessException(
                "本地用户档案不存在（sys_user 无对应记录），请联系管理员建档。",
                ErrorCodes.AuthFailed);
        }

        var permissions = await data.CallAsync<UserPermissionsRow>(
            "fn_user_permissions",
            new Dictionary<string, object?> { ["p_user_id"] = row.Id },
            cancellationToken).ConfigureAwait(false);

        var granted = permissions.FirstOrDefault() ?? new UserPermissionsRow();

        return new UserContext
        {
            UserId = row.Id,
            Username = string.IsNullOrWhiteSpace(row.Username) ? identity.Username ?? identity.Subject : row.Username,
            RealName = row.RealName,
            ActorType = string.IsNullOrWhiteSpace(row.ActorType) ? "HUMAN" : row.ActorType,
            RoleCodes = granted.RoleCodes,
            Permissions = new HashSet<string>(granted.PermissionCodes, StringComparer.Ordinal),
        };
    }

    private static async Task<IReadOnlyList<TenantInfo>> ListMembershipsAsync(
        DbSession db,
        string subject,
        CancellationToken cancellationToken)
    {
        var rows = await db.QueryRowsAsync(
            """
            select t.id, t.code, t.name, t.keycloak_org_alias, tm.app_role
            from techbase.tenants t
            join techbase.tenant_members tm on tm.tenant_id = t.id
            where tm.subject = @subject
            order by t.code
            """,
            new { subject },
            cancellationToken).ConfigureAwait(false);

        return rows
            .Select(r => new TenantInfo(
                (Guid)r["id"]!,
                Convert.ToString(r["code"]) ?? string.Empty,
                Convert.ToString(r["name"]) ?? string.Empty,
                r["keycloak_org_alias"] as string,
                Convert.ToString(r["app_role"]) ?? "USER"))
            .ToList();
    }

    private static async Task<bool> BelongsToOrgAsync(
        DbSession db,
        TenantInfo membership,
        IReadOnlyCollection<Guid> orgIds,
        CancellationToken cancellationToken)
    {
        var orgId = await db.ScalarAsync<Guid?>(
            "select keycloak_org_id from techbase.tenants where id = @id",
            new { id = membership.Id },
            cancellationToken).ConfigureAwait(false);

        return orgId is not null && orgIds.Contains(orgId.Value);
    }

    private static async Task<(Guid Id, string Code, string? OrgAlias)?> FindTenantByOrgAsync(
        DbSession db,
        IReadOnlyCollection<Guid> orgIds,
        CancellationToken cancellationToken)
    {
        if (orgIds.Count != 1)
        {
            // 多个 Org 且没指定 → 不猜
            return null;
        }

        var row = await db.QueryRowAsync(
            "select id, code, keycloak_org_alias from techbase.tenants where keycloak_org_id = @orgId and status = 1",
            new { orgId = orgIds.First() },
            cancellationToken).ConfigureAwait(false);

        return row is null
            ? null
            : ((Guid)row["id"]!, Convert.ToString(row["code"]) ?? string.Empty, row["keycloak_org_alias"] as string);
    }

    private async Task ProvisionAsync(
        DbSession db,
        string subject,
        string? username,
        string? email,
        string? realName,
        (Guid Id, string Code, string? OrgAlias) tenant,
        CancellationToken cancellationToken)
    {
        await db.ExecuteAsync(
            """
            insert into techbase.tenant_members (tenant_id, subject, username, email, real_name, app_role)
            values (@tenantId, @subject, @username, @email, @realName, 'USER')
            on conflict (tenant_id, subject) do nothing
            """,
            new
            {
                tenantId = tenant.Id,
                subject,
                username = username ?? subject,
                email,
                realName = realName ?? username ?? subject,
            },
            cancellationToken).ConfigureAwait(false);

        var userId = await db.InsertReturningIdAsync(
            """
            insert into techbase.sys_user (tenant_id, username, real_name, email, subject, actor_type, status)
            values (@tenantId, @username, @realName, @email, @subject, 'HUMAN', 1)
            on conflict (tenant_id, username) do update set subject = excluded.subject
            returning id
            """,
            new
            {
                tenantId = tenant.Id,
                username = username ?? subject,
                realName = realName ?? username ?? subject,
                email,
                subject,
            },
            cancellationToken).ConfigureAwait(false);

        var roleId = await db.ScalarAsync<long?>(
            "select id from techbase.sys_role where tenant_id = @tenantId and code = @code and status = 1",
            new { tenantId = tenant.Id, code = _app.DefaultRoleCode },
            cancellationToken).ConfigureAwait(false);

        if (roleId is not null)
        {
            await db.ExecuteAsync(
                """
                insert into techbase.sys_user_role (tenant_id, user_id, role_id)
                values (@tenantId, @userId, @roleId)
                on conflict do nothing
                """,
                new { tenantId = tenant.Id, userId, roleId = roleId.Value },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            logger.LogWarning(
                "默认角色 {Role} 在租户 {Tenant} 中不存在，自动建档的用户没有任何角色。",
                _app.DefaultRoleCode,
                tenant.Code);
        }
    }

    private static TenantResolution Ok(
        DbSession db,
        string subject,
        TenantInfo tenant,
        string claimsJson,
        CancellationToken cancellationToken)
    {
        var effective = InjectTenantClaim(claimsJson, tenant.Id);
        return new TenantResolution(true, tenant.Id, tenant.OrgAlias ?? tenant.Code, effective, null, [tenant]);
    }

    private static TenantResolution Fail(string error, IReadOnlyList<TenantInfo> candidates)
        => new(false, null, null, null, error, candidates);

    private static IReadOnlyList<Guid> ExtractOrgIds(string claimsJson)
    {
        try
        {
            if (JsonNode.Parse(claimsJson) is not JsonObject root
                || root["organization"] is not JsonObject organizations)
            {
                return [];
            }

            var ids = new List<Guid>();
            foreach (var organization in organizations)
            {
                if (organization.Value is JsonObject value
                    && value["id"]?.GetValue<string>() is { } id
                    && Guid.TryParse(id, out var parsed))
                {
                    ids.Add(parsed);
                }
            }

            return ids;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string InjectTenantClaim(string claimsJson, Guid tenantId)
    {
        var root = JsonNode.Parse(claimsJson) as JsonObject ?? new JsonObject();
        root["tenant_id"] = tenantId.ToString();
        return root.ToJsonString();
    }
}
