using Npgsql;
using TechBase.Shared;

namespace TechBase.Data;

/// <summary>
/// 连接串解析：显式配置优先；否则用 <see cref="DatabaseOptions"/> 的部件 + 口令拼出来。
/// 口令只从环境变量或底座栈 <c>.env</c> 取，不写进 appsettings.json。
/// </summary>
public static class DatabaseConnection
{
    public static string Resolve(DatabaseOptions options, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var password = FirstNonEmpty(
            options.Password,
            Environment.GetEnvironmentVariable("POSTGRES_PASSWORD"),
            StackEnvFile.Read("POSTGRES_PASSWORD", options.EnvFile));

        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                "数据库连接未配置：Database:App / Database:Admin 为空，且没有 Database:Password、"
                + "环境变量 POSTGRES_PASSWORD 或 .env 里的 POSTGRES_PASSWORD（先跑 ./scripts/init-env.sh）。");
        }

        return new NpgsqlConnectionStringBuilder
        {
            Host = options.Host,
            Port = options.Port,
            Database = options.Name,
            Username = options.Username,
            Password = password,
        }.ConnectionString;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
