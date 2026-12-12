using Microsoft.Extensions.Options;
using TechBase.Shared;

namespace TechBase.Data;

public sealed class DbSessionFactory(IOptions<DatabaseOptions> options)
{
    private readonly DatabaseOptions _options = options.Value;
    private string? _app;
    private string? _admin;

    /// <summary>业务会话：受 RLS 约束。</summary>
    public Task<DbSession> OpenTenantAsync(RequestIdentity identity, CancellationToken cancellationToken = default)
        => DbSession.OpenTenantAsync(App, identity, _options.CommandTimeoutSeconds, cancellationToken);

    /// <summary>管理会话：绕过 RLS，仅用于迁移、种子、租户解析与自动建档。</summary>
    public Task<DbSession> OpenAdminAsync(CancellationToken cancellationToken = default)
        => DbSession.OpenAdminAsync(Admin, _options.CommandTimeoutSeconds, cancellationToken);

    private string App => _app ??= DatabaseConnection.Resolve(_options, _options.App);

    private string Admin => _admin ??= DatabaseConnection.Resolve(_options, _options.Admin);
}
