using System.Text.Json.Serialization;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

/// <summary>
/// PostgREST 表模型。业务读全部经由 Supabase .NET SDK 的 <c>Table&lt;T&gt;()</c>，
/// 列名用 <see cref="ColumnAttribute"/> 显式声明，不依赖命名策略推断。
/// 写不走这些模型：写统一收口成 SQL 函数 + RPC（见 migrations/003 起）。
/// </summary>
[Table("tenants")]
public sealed class TenantRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public Guid Id { get; set; }

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("keycloak_org_id")] public Guid? KeycloakOrgId { get; set; }

    [Column("keycloak_org_alias")] public string? KeycloakOrgAlias { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("tenant_members")]
public sealed class TenantMemberRow : BaseModel
{
    [PrimaryKey("tenant_id,subject", false)]
    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("subject")] public string Subject { get; set; } = string.Empty;

    [Column("username")] public string? Username { get; set; }

    [Column("email")] public string? Email { get; set; }

    [Column("real_name")] public string? RealName { get; set; }

    [Column("app_role")] public string AppRole { get; set; } = "USER";

    [Column("synced_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime SyncedAt { get; set; }
}

[Table("sys_user")]
public sealed class SysUserRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("username")] public string Username { get; set; } = string.Empty;

    [Column("password_hash")] public string? PasswordHash { get; set; }

    [Column("real_name")] public string? RealName { get; set; }

    [Column("email")] public string? Email { get; set; }

    [Column("phone")] public string? Phone { get; set; }

    [Column("actor_type")] public string ActorType { get; set; } = "HUMAN";

    [Column("department_id")] public long? DepartmentId { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("subject")] public string? Subject { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("sys_role")]
public sealed class SysRoleRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("parent_id")] public long ParentId { get; set; }

    [Column("description")] public string? Description { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("sys_permission")]
public sealed class SysPermissionRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("target_type")] public string TargetType { get; set; } = string.Empty;

    [Column("target_ref")] public string TargetRef { get; set; } = string.Empty;

    [Column("data_scope")] public string DataScope { get; set; } = "ALL";

    [Column("abac_condition")] public string? AbacCondition { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }
}

[Table("sys_resource")]
public sealed class SysResourceRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("parent_id")] public long ParentId { get; set; }

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("permission_code")] public string? PermissionCode { get; set; }

    [Column("type")] public string Type { get; set; } = string.Empty;

    [Column("path")] public string? Path { get; set; }

    [Column("component")] public string? Component { get; set; }

    [Column("icon")] public string? Icon { get; set; }

    [Column("http_method")] public string? HttpMethod { get; set; }

    [Column("sort_order")] public int SortOrder { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("sys_user_role")]
public sealed class SysUserRoleRow : BaseModel
{
    [PrimaryKey("user_id,role_id", false)]
    [Column("user_id")] public long UserId { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("role_id")] public long RoleId { get; set; }
}

[Table("sys_role_permission")]
public sealed class SysRolePermissionRow : BaseModel
{
    [PrimaryKey("role_id,permission_id", false)]
    [Column("role_id")] public long RoleId { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("permission_id")] public long PermissionId { get; set; }
}

[Table("sys_role_resource")]
public sealed class SysRoleResourceRow : BaseModel
{
    [PrimaryKey("role_id,resource_id", false)]
    [Column("role_id")] public long RoleId { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("resource_id")] public long ResourceId { get; set; }
}
