using TechBase.Data;

namespace TechBase.Core.Services;

/// <summary>
/// 审计日志写入。写面收口成 techbase.fn_audit_log（见 migrations/006、009）：
/// 表上已经没有 authenticated 的 insert 权限，只能走函数。
/// </summary>
public static class AuditService
{
    /// <summary>
    /// 业务路径：走 PostgREST RPC。租户由库里的 current_tenant_id() 决定，不接受客户端传参；
    /// 用户身份由函数按 token 校验（见 migrations/009），调用方传的值只是声明。
    /// </summary>
    public static Task WriteAsync(
        TenantData data,
        long? userId,
        string? username,
        string action,
        string? detail = null,
        CancellationToken cancellationToken = default)
        => data.ExecuteAsync(
            "fn_audit_log",
            new Dictionary<string, object?>
            {
                ["p_user_id"] = userId,
                ["p_username"] = username,
                ["p_action"] = action,
                ["p_detail"] = detail,
            });
}
