using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

/// <summary>
/// 读函数 / 视图返回的行模型。函数不走表，所以不需要 <see cref="TableAttribute"/>，
/// 但列名仍显式声明，避免依赖命名策略。
/// </summary>
public sealed class UserPermissionsRow : BaseModel
{
    [Column("role_ids")] public long[] RoleIds { get; set; } = [];

    [Column("role_codes")] public string[] RoleCodes { get; set; } = [];

    [Column("permission_codes")] public string[] PermissionCodes { get; set; } = [];
}

/// <summary>techbase.my_tenants() 的返回行。</summary>
public sealed class MyTenantRow : BaseModel
{
    [Column("id")] public Guid Id { get; set; }

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("keycloak_org_alias")] public string? KeycloakOrgAlias { get; set; }

    [Column("app_role")] public string AppRole { get; set; } = "USER";
}

/// <summary>techbase.fn_flow_assignee() 的返回行。</summary>
public sealed class FlowAssigneeRow : BaseModel
{
    [Column("id")] public long Id { get; set; }

    [Column("name")] public string? Name { get; set; }
}

/// <summary>techbase.request_tenant_hint() 的返回行：X-Tenant 请求头解析结果。</summary>
public sealed class RequestTenantHintRow : BaseModel
{
    [Column("id")] public Guid? Id { get; set; }

    [Column("alias")] public string? Alias { get; set; }
}
