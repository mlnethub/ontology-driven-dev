using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace TechBase.Data;

/// <summary>
/// 一次数据库会话。原生 SQL + 行字典，不引入 ORM（对齐底座「不引入 ORM」的纪律）。
/// 租户会话在事务里执行 set_config('request.jwt.claims') + set local role authenticated，
/// 之后的每条语句都受 RLS 约束。
/// </summary>
public sealed class DbSession : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private NpgsqlTransaction? _transaction;
    private bool _disposed;

    private DbSession(NpgsqlConnection connection, int commandTimeoutSeconds)
    {
        _connection = connection;
        CommandTimeoutSeconds = commandTimeoutSeconds;
    }

    public int CommandTimeoutSeconds { get; }

    public bool HasTransaction => _transaction is not null;

    public static async Task<DbSession> OpenTenantAsync(
        string connectionString,
        RequestIdentity identity,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        var session = await OpenRawAsync(connectionString, commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        await session.BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // is_local=true：只在当前事务内生效，事务结束自动还原。
            await session.ExecuteAsync(
                "select set_config('request.jwt.claims', @claims, true)",
                new { claims = identity.ClaimsJson },
                cancellationToken).ConfigureAwait(false);
            await session.ExecuteAsync("set local role authenticated", null, cancellationToken).ConfigureAwait(false);
            // 业务对象全在 techbase schema；AI 只读 SQL 允许写非限定表名，靠这条 search_path 落到正确 schema。
            // public 留在后面兜底（Supabase 自带对象），不会遮蔽 techbase。
            await session.ExecuteAsync(
                "set local search_path to techbase, public", null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                "无法切换到 authenticated 角色：请确认迁移 000_supabase_compat.sql 已执行，且连接角色是 authenticated 的成员。",
                ex);
        }

        return session;
    }

    public static async Task<DbSession> OpenAdminAsync(
        string connectionString,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken = default)
        => await OpenRawAsync(connectionString, commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);

    private static async Task<DbSession> OpenRawAsync(
        string connectionString,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Database 连接串未配置（Database:App / Database:Admin）。");
        }

        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return new DbSession(connection, commandTimeoutSeconds);
    }

    public async Task BeginAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is not null)
        {
            throw new InvalidOperationException("事务已开启。");
        }

        _transaction = await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is null)
        {
            return;
        }

        await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        await _transaction.DisposeAsync().ConfigureAwait(false);
        _transaction = null;
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is null)
        {
            return;
        }

        await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        await _transaction.DisposeAsync().ConfigureAwait(false);
        _transaction = null;
    }

    public async Task<List<Dictionary<string, object?>>> QueryRowsAsync(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = CreateCommand(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public async Task<Dictionary<string, object?>?> QueryRowAsync(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var rows = await QueryRowsAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<T?> ScalarAsync<T>(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = CreateCommand(sql, parameters);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (value is null || value is DBNull)
        {
            return default;
        }

        // T 可能是 long?/Guid?：Convert.ChangeType 不接受可空类型，要先取底层类型
        var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (value.GetType() == targetType)
        {
            return (T)value;
        }

        return (T)Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    public async Task<int> ExecuteAsync(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        await using var command = CreateCommand(sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>执行 INSERT ... RETURNING id，返回新主键。</summary>
    public async Task<long> InsertReturningIdAsync(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default)
        => await ScalarAsync<long>(sql, parameters, cancellationToken).ConfigureAwait(false);

    private NpgsqlCommand CreateCommand(string sql, object? parameters)
    {
        var command = new NpgsqlCommand(sql, _connection, _transaction)
        {
            CommandTimeout = CommandTimeoutSeconds,
        };

        if (parameters is not null)
        {
            foreach (var property in parameters.GetType().GetProperties())
            {
                if (property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                command.Parameters.Add(CreateParameter(property.Name, property.GetValue(parameters)));
            }
        }

        return command;
    }

    /// <summary>
    /// 参数绑定：标量原样交给 Npgsql；JsonNode / JsonElement / JsonDocument / 字典 按 jsonb 传，
    /// 免得每个 jsonb 列都要在 SQL 里写 @x::jsonb。
    /// </summary>
    private static NpgsqlParameter CreateParameter(string name, object? value)
    {
        var parameter = new NpgsqlParameter(name, DBNull.Value);
        switch (value)
        {
            case null:
                break;
            case JsonNode node:
                parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
                parameter.Value = node.ToJsonString();
                break;
            case JsonElement element:
                parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
                parameter.Value = element.GetRawText();
                break;
            case JsonDocument document:
                parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
                parameter.Value = document.RootElement.GetRawText();
                break;
            case IDictionary<string, object?> map:
                parameter.NpgsqlDbType = NpgsqlDbType.Jsonb;
                parameter.Value = JsonSerializer.Serialize(map);
                break;
            default:
                parameter.Value = value;
                break;
        }

        return parameter;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_transaction is not null)
        {
            try
            {
                await _transaction.RollbackAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 连接已断开时回滚失败无需再处理
            }

            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
