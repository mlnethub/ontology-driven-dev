using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Mcp;

/// <summary>
/// MCP 进程的身份与租户会话。
///
/// 切到 PostgREST 之后必须有 Keycloak access token 才能过 RLS，stdio 模式拿不到用户 token，
/// 所以由 <see cref="KeycloakTokenProvider"/> 用配置的服务账号自取（password grant）并缓存；
/// 租户解析仍走与 HTTP 完全相同的链路（IdentityService + 管理连接），
/// 业务读写走 <see cref="TenantData"/>（SDK/PostgREST），AI 只读 SQL 继续用 Npgsql 租户会话。
/// </summary>
public sealed class McpSession(
    DbSessionFactory factory,
    SupabaseClientFactory supabase,
    IdentityService identityService,
    KeycloakTokenProvider tokenProvider,
    ICapabilityRegistry capabilities,
    OntologyRegistry ontology,
    IServiceProvider services,
    IOptions<McpOptions> options,
    ILogger<McpSession> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RequestIdentity? _identity;
    private UserContext? _user;
    private TenantData? _data;

    public OntologyRegistry Ontology => ontology;

    public ICapabilityRegistry Capabilities => capabilities;

    public async Task<(RequestIdentity Identity, UserContext User)> ResolveAsync(CancellationToken cancellationToken)
    {
        if (_identity is not null && _user is not null)
        {
            return (_identity, _user);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_identity is not null && _user is not null)
            {
                return (_identity, _user);
            }

            var token = await tokenProvider.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            var claimsJson = DecodeClaims(token);

            var subject = ReadClaim(claimsJson, "sub")
                          ?? FirstNonEmpty(options.Value.Subject, Environment.GetEnvironmentVariable("TECHBASE_MCP_SUBJECT"));
            if (string.IsNullOrWhiteSpace(subject))
            {
                throw new InvalidOperationException("MCP 服务身份的 token 里没有 sub，且未配置 Mcp:Subject。");
            }

            var username = ReadClaim(claimsJson, "preferred_username") ?? options.Value.Username;
            var email = ReadClaim(claimsJson, "email");
            var realName = ReadClaim(claimsJson, "name");
            var tenant = FirstNonEmpty(options.Value.Tenant, Environment.GetEnvironmentVariable("TECHBASE_TENANT"));

            var resolution = await identityService
                .ResolveTenantAsync(subject, username, email, realName, claimsJson, tenant, cancellationToken)
                .ConfigureAwait(false);

            if (!resolution.Ok)
            {
                throw new InvalidOperationException(resolution.Error ?? "MCP 身份无法解析租户。");
            }

            var identity = new RequestIdentity
            {
                Subject = subject,
                Username = username,
                Email = email,
                RealName = realName,
                ClaimsJson = resolution.EffectiveClaimsJson!,
                AccessToken = token,
                TenantId = resolution.TenantId,
                TenantAlias = resolution.TenantAlias,
            };

            var data = new TenantData(supabase.Create(identity));
            var user = await identityService.LoadUserAsync(data, identity, cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "MCP 身份就绪：subject={Subject} tenant={Tenant} user={User} roles={Roles}",
                subject,
                resolution.TenantAlias,
                user.Username,
                string.Join(",", user.RoleCodes));

            _identity = identity;
            _user = user;
            _data = data;
            return (identity, user);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 执行一段工作。业务读写用 <see cref="TenantData"/>；Npgsql 租户会话**懒开**，
    /// 只有 AI 只读 SQL 调 <see cref="McpCallContext.OpenDbAsync"/> 才建连接，调用结束统一释放。
    /// 注意：迁到 RPC 后每次调用自带提交，不再有「工具调用结束统一提交/回滚」的语义。
    /// </summary>
    public async Task<T> RunAsync<T>(
        Func<McpCallContext, Task<T>> work,
        CancellationToken cancellationToken)
    {
        var (identity, user) = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        var data = _data ??= new TenantData(supabase.Create(identity));

        DbSession? db = null;
        var call = new McpCallContext(
            data,
            user,
            identity,
            async ct =>
            {
                db ??= await factory.OpenTenantAsync(identity, ct).ConfigureAwait(false);
                return db;
            });

        try
        {
            return await work(call).ConfigureAwait(false);
        }
        finally
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public CapabilityContext CreateContext(McpCallContext call, CancellationToken cancellationToken)
        => new()
        {
            Data = call.Data,
            OpenDbAsync = call.OpenDbAsync,
            Identity = call.Identity,
            User = call.User,
            Services = services,
            CancellationToken = cancellationToken,
        };

    /// <summary>解码 JWT 载荷（只读 claims，不验签 —— 验签由 PostgREST 与库侧负责）。</summary>
    private static string DecodeClaims(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            throw new InvalidOperationException("MCP access token 不是合法 JWT。");
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("MCP access token 的 payload 不是合法 base64url。", ex);
        }
    }

    private static string? ReadClaim(string claimsJson, string name)
    {
        try
        {
            return JsonNode.Parse(claimsJson) is JsonObject root ? root[name]?.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

/// <summary>
/// 一次 MCP 工具调用的上下文：业务数据会话 + 身份 + 用户，
/// 外加一个**懒开**的 Npgsql 租户会话（只有 AI 只读 SQL 会用到）。
/// </summary>
public sealed class McpCallContext(
    TenantData data,
    UserContext user,
    RequestIdentity identity,
    Func<CancellationToken, Task<DbSession>> openDb)
{
    public TenantData Data { get; } = data;

    public UserContext User { get; } = user;

    public RequestIdentity Identity { get; } = identity;

    /// <summary>同一调用内多次调用只开一次；由 <see cref="McpSession.RunAsync{T}"/> 负责释放。</summary>
    public Task<DbSession> OpenDbAsync(CancellationToken cancellationToken = default) => openDb(cancellationToken);
}
