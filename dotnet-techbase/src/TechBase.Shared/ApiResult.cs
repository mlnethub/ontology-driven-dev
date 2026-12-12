namespace TechBase.Shared;

/// <summary>统一响应信封：与 techbase 的 {success,message,data,errorCode,traceId} 完全一致。</summary>
public sealed record ApiResult<T>(bool Success, string Message, T? Data, string? ErrorCode, string? TraceId)
{
    public static ApiResult<T> Ok(T? data, string message = "ok") => new(true, message, data, null, null);

    public static ApiResult<T> Fail(string message, string? errorCode = null, string? traceId = null)
        => new(false, message, default, errorCode, traceId);
}

/// <summary>分页响应：字段名经 SnakeCaseLower 序列化后即 list/total/page/size。</summary>
public sealed record PageResult<T>(List<T> List, long Total, int Page, int Size);

/// <summary>业务异常：由 API 层统一转成 success=false 的响应，不改 HTTP 状态（沿用底座约定）。</summary>
public sealed class BusinessException : Exception
{
    public BusinessException(string message, string? errorCode = null) : base(message)
    {
        ErrorCode = errorCode;
    }

    public string? ErrorCode { get; }
}

public static class ErrorCodes
{
    public const string AuthInvalid = "AUTH_INVALID";
    public const string AuthFailed = "AUTH_FAILED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string BusinessError = "BUSINESS_ERROR";
    public const string InternalError = "INTERNAL_ERROR";
    public const string TenantUnresolved = "TENANT_UNRESOLVED";
    public const string AiNotConfigured = "AI_NOT_CONFIGURED";
    public const string SqlRejected = "SQL_REJECTED";
}

public static class AuthModes
{
    public const string Keycloak = "keycloak";
    public const string Local = "local";
}
