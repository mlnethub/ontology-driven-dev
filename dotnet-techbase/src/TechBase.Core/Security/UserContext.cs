namespace TechBase.Core.Security;

/// <summary>当前请求在当前租户下的本地身份与权限（来自 sys_user / sys_role / sys_permission）。</summary>
public sealed class UserContext
{
    public required long UserId { get; init; }

    public required string Username { get; init; }

    public string? RealName { get; init; }

    public string ActorType { get; init; } = "HUMAN";

    public required IReadOnlyList<string> RoleCodes { get; init; }

    public required IReadOnlySet<string> Permissions { get; init; }

    public bool IsSuperAdmin => Permissions.Contains("*");

    public bool Has(string permissionCode) => IsSuperAdmin || Permissions.Contains(permissionCode);

    public static UserContext Anonymous { get; } = new()
    {
        UserId = 0,
        Username = "anonymous",
        RoleCodes = [],
        Permissions = new HashSet<string>(StringComparer.Ordinal),
    };
}
