using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Api.Security;

/// <summary>
/// 本地模式（Auth:Mode=local）的签名密钥解析。
///
/// 本地 token 要能被 PostgREST 接受，密钥必须与栈里的 <c>JWT_SECRET</c> 同源
/// （PostgREST 的合并 JWKS 里那份 oct 密钥就是它）。解析顺序：
/// 显式配置 → 环境变量 JWT_SECRET → 底座栈 .env 的同名键。
/// </summary>
public static class LocalTokenSecret
{
    public static string Resolve(AuthOptions options)
    {
        var secret = options.LocalSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = Environment.GetEnvironmentVariable("JWT_SECRET");
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = StackEnvFile.Read("JWT_SECRET", options.EnvFile);
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException(
                "本地模式需要签名密钥：请设置 Auth:LocalSecret、环境变量 JWT_SECRET，或底座栈 .env 里的 JWT_SECRET。");
        }

        return secret;
    }
}
