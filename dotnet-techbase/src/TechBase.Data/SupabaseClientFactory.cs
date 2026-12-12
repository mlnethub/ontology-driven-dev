using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using TechBase.Shared;
using SdkOptions = Supabase.SupabaseOptions;

namespace TechBase.Data;

/// <summary>
/// 按请求身份创建 Supabase SDK 客户端。
///
/// 约定（与 supabase-keycloak 财务栈一致）：
///   · 走网关（nginx 剥 /rest/v1），不直连 PostgREST 调试口；
///   · apikey 用 anon key，身份用 Keycloak access token（ThirdPartyAccessToken），
///     角色由 token 的 role=authenticated claim 决定，租户边界由 RLS 兜底；
///   · 关掉自动刷新与 Realtime —— 身份由请求本身携带，不存在会话续期；
///   · 租户选择走 X-Tenant 请求头，由 techbase.current_tenant_id() 在库里校验
///     （Organization claim 必须覆盖该租户 + tenant_members 必须有投影）。
///
/// ⚠️ 租户头必须由我们自己的 DelegatingHandler 注入：实测 SupabaseOptions.Headers
/// 不会转发到 Postgrest 客户端（Postgrest.Options.Headers 为空），只靠它多 Org 用户会解析不出租户。
///
/// 每个请求一个客户端；HttpClient 按租户缓存（租户数量很少），底层 SocketsHttpHandler 共享，
/// 连接池不受影响。
/// </summary>
public sealed class SupabaseClientFactory : IDisposable
{
    private readonly SupabaseOptions _options;
    private readonly SocketsHttpHandler _handler;
    private readonly ConcurrentDictionary<string, HttpClient> _httpByTenant = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _anonKey;

    public SupabaseClientFactory(IOptions<SupabaseOptions> options)
    {
        _options = options.Value;
        _anonKey = ResolveAnonKey(_options);
        _handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
    }

    public string BaseUrl => _options.Url.TrimEnd('/');

    public Supabase.Client Create(RequestIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(identity.AccessToken))
        {
            throw new InvalidOperationException(
                "RequestIdentity.AccessToken 为空：走 PostgREST 必须携带 Keycloak access token。");
        }

        var tenant = !string.IsNullOrWhiteSpace(identity.TenantAlias)
            ? identity.TenantAlias!
            : identity.TenantId?.ToString() ?? string.Empty;

        return new Supabase.Client(
            BaseUrl,
            _anonKey,
            new SdkOptions
            {
                Schema = _options.Schema,
                AutoConnectRealtime = false,
                AutoRefreshToken = false,
                HttpClient = HttpClientFor(tenant),
                ThirdPartyAccessToken = _ => Task.FromResult<string?>(identity.AccessToken),
            });
    }

    private HttpClient HttpClientFor(string tenant)
        => _httpByTenant.GetOrAdd(tenant, key => new HttpClient(
            new TenantHeaderHandler(_options.TenantHeader, key) { InnerHandler = _handler })
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)),
        });

    private static string ResolveAnonKey(SupabaseOptions options)
    {
        var key = options.AnonKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            key = Environment.GetEnvironmentVariable("ANON_KEY");
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            key = StackEnvFile.Read("ANON_KEY", options.EnvFile);
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException(
                "未配置 Supabase anon key：请设置 Supabase:AnonKey、环境变量 ANON_KEY，或底座栈 .env 里的 ANON_KEY。");
        }

        return key;
    }

    public void Dispose()
    {
        foreach (var client in _httpByTenant.Values)
        {
            // TenantHeaderHandler 不释放共享的 inner handler，这里只是断开引用
            client.Dispose();
        }

        _httpByTenant.Clear();
        _handler.Dispose();
    }

    /// <summary>给每个请求补上租户选择头；不改动 SDK 自己设置的 apikey / Authorization。</summary>
    private sealed class TenantHeaderHandler(string header, string value) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(value) && !request.Headers.Contains(header))
            {
                request.Headers.TryAddWithoutValidation(header, value);
            }

            return base.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            // 共享的 SocketsHttpHandler 由工厂统一释放，避免第一个被释放的客户端把连接池带走
        }
    }
}
