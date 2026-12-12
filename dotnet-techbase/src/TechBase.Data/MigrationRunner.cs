using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TechBase.Shared;

namespace TechBase.Data;

/// <summary>
/// 序号迁移：按文件名顺序执行 migrations/*.sql，已执行的记录在 techbase.schema_migrations。
/// 与 supabase-keycloak 栈一致 —— 表结构变更走 SQL 迁移文件，由人可读、可回放。
/// </summary>
public sealed class MigrationRunner(
    IOptions<DatabaseOptions> options,
    ILogger<MigrationRunner> logger)
{
    private readonly DatabaseOptions _options = options.Value;

    public async Task<int> RunAsync(string migrationsDir, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(migrationsDir))
        {
            logger.LogWarning("迁移目录不存在：{Dir}", migrationsDir);
            return 0;
        }

        var files = Directory.GetFiles(migrationsDir, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        if (files.Count == 0)
        {
            logger.LogWarning("迁移目录为空：{Dir}", migrationsDir);
            return 0;
        }

        await using var connection = new NpgsqlConnection(DatabaseConnection.Resolve(_options, _options.Admin));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var ensure = new NpgsqlCommand(
            """
            -- 迁移记录表也在 techbase schema 里；schema 可能还没建（000 迁移之前）
            create schema if not exists techbase;
            create table if not exists techbase.schema_migrations (
              version    text primary key,
              applied_at timestamptz not null default now()
            )
            """, connection))
        {
            await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var select = new NpgsqlCommand("select version from techbase.schema_migrations", connection))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                applied.Add(reader.GetString(0));
            }
        }

        var count = 0;
        foreach (var file in files)
        {
            var version = Path.GetFileNameWithoutExtension(file);
            if (applied.Contains(version))
            {
                continue;
            }

            var sql = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // 无参数 → Npgsql 走简单查询协议，可一次执行多条语句（含 do $$ ... $$ 块）
                await using (var command = new NpgsqlCommand(sql, connection, transaction))
                {
                    command.CommandTimeout = Math.Max(_options.CommandTimeoutSeconds, 120);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var record = new NpgsqlCommand(
                    "insert into techbase.schema_migrations (version) values (@v)", connection, transaction))
                {
                    record.Parameters.AddWithValue("v", version);
                    await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                count++;
                logger.LogInformation("已应用迁移 {Version}", version);
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException($"迁移 {version} 执行失败：{ex.Message}", ex);
            }
        }

        // PostgREST 的 schema cache 是启动时快照：DDL 之后不重载，新表 / 新函数在 REST 里一直 404。
        // 显式 NOTIFY 兜底（没有 PostgREST 在听时也无害）。
        await using (var reload = new NpgsqlCommand("notify pgrst, 'reload schema'", connection))
        {
            await reload.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return count;
    }
}
