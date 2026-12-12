using Microsoft.Extensions.Options;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Api.Security;

/// <summary>
/// 认证之后、授权之前：把 token 的原始 claims 解析成「身份 + 租户」。
/// 解析不出租户（多 Org 未指定 / Organization 未映射 / 无成员投影）时直接 400，不猜。
/// </summary>
public sealed class TenantResolutionMiddleware(
    RequestDelegate next,
    IOptions<AppOptions> appOptions,
    IdentityService identityService,
    ILogger<TenantResolutionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var claimsJson = JwtPayload.Decode(authorization[7..].Trim());
        if (claimsJson is null)
        {
            await WriteAsync(context, 401, "登录令牌无效", ErrorCodes.AuthInvalid).ConfigureAwait(false);
            return;
        }

        var subject = JwtPayload.ReadClaim(claimsJson, "sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            await WriteAsync(context, 401, "登录令牌缺少 sub", ErrorCodes.AuthInvalid).ConfigureAwait(false);
            return;
        }

        var username = JwtPayload.ReadClaim(claimsJson, "preferred_username")
                       ?? JwtPayload.ReadClaim(claimsJson, "username");
        var email = JwtPayload.ReadClaim(claimsJson, "email");
        var realName = JwtPayload.ReadClaim(claimsJson, "name");

        var tenantHeader = context.Request.Headers[appOptions.Value.TenantHeader].ToString();
        var resolution = await identityService.ResolveTenantAsync(
            subject,
            username,
            email,
            realName,
            claimsJson,
            string.IsNullOrWhiteSpace(tenantHeader) ? null : tenantHeader,
            context.RequestAborted).ConfigureAwait(false);

        if (!resolution.Ok)
        {
            logger.LogWarning("租户解析失败：subject={Subject} reason={Reason}", subject, resolution.Error);
            await WriteAsync(context, 400, resolution.Error ?? "无法解析租户", ErrorCodes.TenantUnresolved)
                .ConfigureAwait(false);
            return;
        }

        context.SetIdentity(new RequestIdentity
        {
            Subject = subject,
            Username = username,
            Email = email,
            RealName = realName,
            ClaimsJson = resolution.EffectiveClaimsJson!,
            AccessToken = authorization[7..].Trim(),
            TenantId = resolution.TenantId,
            TenantAlias = resolution.TenantAlias,
        });

        await next(context).ConfigureAwait(false);
    }

    private static Task WriteAsync(HttpContext context, int statusCode, string message, string errorCode)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsJsonAsync(new ApiResult<object?>(false, message, null, errorCode, null));
    }
}
