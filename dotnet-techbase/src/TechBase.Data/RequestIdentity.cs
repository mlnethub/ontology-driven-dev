namespace TechBase.Data;

/// <summary>
/// 一次请求（或一次 MCP 调用）的身份。
/// ClaimsJson 是「原始 token claims + 可能注入的 tenant_id」，原样写进 request.jwt.claims，
/// 让 current_tenant_id() 与 RLS 拿到与 Keycloak 一致的语义（管理连接 / AI 只读连接用）。
/// AccessToken 是原始 JWT：业务路径走 PostgREST 时原样作为 Authorization 发送，
/// 租户选择由 X-Tenant 请求头表达（数据库侧校验，见 migrations/003）。
/// </summary>
public sealed class RequestIdentity
{
    public required string Subject { get; init; }

    public string? Username { get; init; }

    public string? Email { get; init; }

    public string? RealName { get; init; }

    public required string ClaimsJson { get; init; }

    /// <summary>原始 access token。走 PostgREST 时必填。</summary>
    public string? AccessToken { get; init; }

    public Guid? TenantId { get; init; }

    public string? TenantAlias { get; init; }

    public bool IsSuperUser { get; init; }
}
