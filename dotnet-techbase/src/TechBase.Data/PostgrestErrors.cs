using System.Text.Json;
using Supabase.Postgrest.Exceptions;
using TechBase.Shared;

namespace TechBase.Data;

/// <summary>
/// PostgREST 错误 → 底座异常。
/// 数据库函数里的 <c>raise exception</c>（SQLSTATE P0001）是业务校验，按底座约定回
/// success=false 而不是 500；权限与登录错误单独映射；其余按基础设施错误抛出。
/// </summary>
public static class PostgrestErrors
{
    public static Exception Translate(PostgrestException exception)
    {
        var (code, message) = ReadError(exception.Content);
        var status = (int)exception.StatusCode;

        if (code == "P0001" || code == "23505")
        {
            return new BusinessException(message, ErrorCodes.BusinessError);
        }

        return status switch
        {
            401 => new BusinessException("登录已过期，请重新登录", ErrorCodes.AuthInvalid),
            403 => new BusinessException(
                string.IsNullOrWhiteSpace(message) ? "无权限执行该操作" : message,
                ErrorCodes.Forbidden),
            404 => new BusinessException(
                string.IsNullOrWhiteSpace(message) ? "请求的数据对象不存在" : message,
                ErrorCodes.NotFound),
            _ => new InvalidOperationException(
                $"PostgREST 请求失败（HTTP {status}，SQLSTATE {code}）：{message}", exception),
        };
    }

    /// <summary>把 SDK 异常原样翻成底座异常，供 API 中间件 / MCP 工具统一收口。</summary>
    public static Exception Translate(Exception exception)
        => exception is PostgrestException postgrest ? Translate(postgrest) : exception;

    private static (string Code, string Message) ReadError(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, content);
            }

            var code = root.TryGetProperty("code", out var codeValue) ? codeValue.ToString() : string.Empty;
            var message = root.TryGetProperty("message", out var messageValue)
                ? messageValue.ToString()
                : content;
            return (code ?? string.Empty, message ?? string.Empty);
        }
        catch (JsonException)
        {
            return (string.Empty, content);
        }
    }
}
