using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Core.Ai;

/// <summary>
/// 只读 SQL 执行器（架构文档 §10.3 / §10.5）：
/// 先过守卫，再在调用方给的 <see cref="DbSession"/> 上执行（租户 RLS 生效），
/// 执行前设置 statement_timeout，超时与报错都转成中文 <see cref="BusinessException"/>。
/// </summary>
public sealed class ReadOnlySqlExecutor
{
    private readonly ReadOnlySqlGuard _guard;
    private readonly AiOptions _options;
    private readonly ILogger<ReadOnlySqlExecutor> _logger;

    public ReadOnlySqlExecutor(
        ReadOnlySqlGuard guard,
        IOptions<AiOptions> options,
        ILogger<ReadOnlySqlExecutor> logger)
    {
        _guard = guard;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<List<Dictionary<string, object?>>> ExecuteAsync(
        DbSession db,
        string sql,
        CancellationToken cancellationToken = default)
    {
        var safe = _guard.Validate(sql);
        var timeoutSeconds = _options.SqlTimeoutSeconds > 0 ? _options.SqlTimeoutSeconds : 10;

        try
        {
            // statement_timeout 必须是字面量，不能走参数绑定。
            await db.ExecuteAsync(
                $"set local statement_timeout = '{timeoutSeconds}s'",
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "设置只读查询超时失败");
            throw new BusinessException($"设置查询超时失败：{ex.Message}", ErrorCodes.SqlRejected);
        }

        try
        {
            var rows = await db.QueryRowsAsync(safe, null, cancellationToken).ConfigureAwait(false);
            var maxRows = _options.MaxRows > 0 ? _options.MaxRows : 200;
            return rows.Count > maxRows ? rows.Take(maxRows).ToList() : rows;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            throw new BusinessException(
                $"查询超时（超过 {timeoutSeconds} 秒），请缩小查询范围后重试。",
                ErrorCodes.SqlRejected);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "只读查询执行失败");
            throw new BusinessException($"只读查询执行失败：{ex.Message}", ErrorCodes.SqlRejected);
        }
    }
}
