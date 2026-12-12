using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TechBase.Shared;

namespace TechBase.Mcp;

/// <summary>
/// MCP（stdio）的 Keycloak token 通道。
///
/// 切到 PostgREST 之后，没有 access token 就过不了 RLS；stdio 模式又拿不到用户 token，
/// 所以用配置的服务账号走 password grant 自取并缓存（对齐 supabase-keycloak 财务栈的 AutoToken）。
/// 也可以直接给环境变量 TECHBASE_MCP_TOKEN —— 已签发的 token 优先，不再取。
/// </summary>
public sealed class KeycloakTokenProvider(
    IOptions<McpOptions> options,
    ILogger<KeycloakTokenProvider> logger)
{
    private static readonly HttpClient Http = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        var staticToken = Environment.GetEnvironmentVariable("TECHBASE_MCP_TOKEN");
        if (!string.IsNullOrWhiteSpace(staticToken))
        {
            return staticToken;
        }

        if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
        {
            return _token;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
            {
                return _token;
            }

            var settings = options.Value;
            var password = FirstNonEmpty(settings.Password, Environment.GetEnvironmentVariable("TECHBASE_MCP_PASSWORD"));
            if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "MCP 服务身份未配置：需要 Mcp:Username + Mcp:Password（或环境变量 TECHBASE_MCP_PASSWORD），"
                    + "或直接提供环境变量 TECHBASE_MCP_TOKEN。");
            }

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = settings.ClientId,
                ["username"] = settings.Username,
                ["password"] = password,
                ["scope"] = settings.Scope,
            };

            var url = $"{settings.Authority.TrimEnd('/')}/protocol/openid-connect/token";
            using var response = await Http
                .PostAsync(url, new FormUrlEncodedContent(form), cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Keycloak 取 token 失败（HTTP {(int)response.StatusCode}）：{body}");
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

            var token = document.RootElement.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("Keycloak 返回的 access_token 为空。");
            }

            var expiresIn = document.RootElement.TryGetProperty("expires_in", out var value) ? value.GetInt32() : 300;
            _token = token;
            // 提前一分钟刷新，避免请求打到库上时刚好过期
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, expiresIn - 60));
            logger.LogInformation("已取得 Keycloak access token，有效期约 {Seconds}s", expiresIn);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
