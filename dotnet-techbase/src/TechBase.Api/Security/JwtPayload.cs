using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using TechBase.Shared;

namespace TechBase.Api.Security;

/// <summary>
/// JWT 载荷解码与本地令牌签发。
/// 租户解析需要「原始 claims JSON」（organization 是对象，.NET 的 ClaimsPrincipal 会把它摊平成字符串），
/// 所以直接从 token 的第二段解出原文，不依赖 claim 映射。
/// </summary>
public static class JwtPayload
{
    public static string? Decode(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = (payload.Length % 4) switch
        {
            2 => payload + "==",
            3 => payload + "=",
            _ => payload,
        };

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string? ReadClaim(string claimsJson, string name)
    {
        try
        {
            return JsonNode.Parse(claimsJson)?[name]?.GetValue<string>();
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// 本地开发模式（Auth:Mode=local）签发与 Keycloak 同形状的令牌。
/// 签名密钥取栈的 JWT_SECRET（见 <see cref="LocalTokenSecret"/>），并带 <c>role=authenticated</c> claim ——
/// 这样 PostgREST 认这份 token 并切到 authenticated 角色，本地登录路径也能走 SDK。
/// </summary>
public sealed class LocalTokenIssuer(IOptions<AuthOptions> options)
{
    private readonly AuthOptions _options = options.Value;

    public string Issue(string subject, string username, string? realName, Guid? organizationId, string? organizationAlias)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, subject),
            new("preferred_username", username),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            // PostgREST 按这个 claim 选数据库角色；缺了会回落到 anon，RLS 一条都不匹配
            new("role", "authenticated"),
        };

        if (!string.IsNullOrWhiteSpace(realName))
        {
            claims.Add(new Claim("name", realName));
        }

        if (organizationId is not null && !string.IsNullOrWhiteSpace(organizationAlias))
        {
            // ⚠️ 必须是 JSON **对象**，不能是 JSON 字符串：库里按
            // jsonb_typeof(jwt -> 'organization') = 'object' 解析（与 Keycloak 的
            // oidc-organization-membership-mapper 同形）。写成字符串的话 org_ids 为空，
            // 「Organization claim 必须覆盖该租户」这条硬边界就静默失效了。
            claims.Add(new Claim(
                "organization",
                JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    [organizationAlias!] = new Dictionary<string, object?> { ["id"] = organizationId.Value.ToString() },
                }),
                Microsoft.IdentityModel.JsonWebTokens.JsonClaimValueTypes.Json));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(LocalTokenSecret.Resolve(_options)));
        var token = new JwtSecurityToken(
            issuer: "techbase-local",
            audience: _options.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(_options.LocalTokenLifetimeMinutes),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
