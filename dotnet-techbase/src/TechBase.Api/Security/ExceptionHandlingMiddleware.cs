using Supabase.Postgrest.Exceptions;
using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Api.Security;

/// <summary>
/// 全局异常收口：业务异常按底座约定回 200 + success=false；其它回 500。
/// 与 techbase 一致（业务校验失败不是 HTTP 错误），但补齐了 errorCode/traceId。
/// </summary>
public sealed class ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (BusinessException ex)
        {
            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(
                new ApiResult<object?>(false, ex.Message, null, ex.ErrorCode ?? ErrorCodes.BusinessError, null))
                .ConfigureAwait(false);
        }
        catch (PostgrestException ex)
        {
            // 数据库函数里的 raise exception 是业务校验；权限/登录错误单独映射。
            var translated = PostgrestErrors.Translate(ex);
            if (translated is not BusinessException)
            {
                logger.LogError(ex, "PostgREST 请求失败：{Path}", context.Request.Path);
            }

            if (context.Response.HasStarted)
            {
                throw;
            }

            var business = translated as BusinessException;
            context.Response.StatusCode = business is null ? 500 : 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(
                new ApiResult<object?>(
                    false,
                    translated.Message,
                    null,
                    business?.ErrorCode ?? ErrorCodes.InternalError,
                    null))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "未处理异常：{Path}", context.Request.Path);
            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(
                new ApiResult<object?>(false, "服务器内部错误：" + ex.Message, null, ErrorCodes.InternalError, null))
                .ConfigureAwait(false);
        }
    }
}
