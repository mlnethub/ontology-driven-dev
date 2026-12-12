using Supabase.Postgrest.Interfaces;
using Supabase.Postgrest.Models;

namespace TechBase.Data;

/// <summary>
/// 业务路径的数据会话：读走 PostgREST（typed model + 过滤器），写走 SQL 函数 + RPC。
/// 取代原来的 Npgsql <see cref="DbSession"/> —— 业务代码不再直连数据库。
///
/// 事务语义变了：PostgREST 每个请求独立提交，所以「必须原子」的多表写已经收成单个
/// 数据库函数（见 migrations/003 起），这里不做、也做不了跨调用事务。
/// </summary>
public sealed class TenantData
{
    private static readonly Dictionary<string, object?> NoArgs = new();

    private readonly Supabase.Client _client;

    public TenantData(Supabase.Client client) => _client = client;

    public IPostgrestClient Postgrest => _client.Postgrest;

    /// <summary>表 / 视图查询构造器。</summary>
    public IPostgrestTable<T> Table<T>()
        where T : BaseModel, new()
        => _client.Postgrest.Table<T>();

    /// <summary>调用返回行集的读函数。</summary>
    public async Task<List<T>> CallAsync<T>(string function, object? args, CancellationToken cancellationToken = default)
        where T : BaseModel, new()
    {
        var response = await _client.Postgrest
            .CallFunction<T>(function, args ?? NoArgs)
            .Get(cancellationToken)
            .ConfigureAwait(false);
        return response.Models;
    }

    /// <summary>调用返回单值的函数（新主键、计数等）。</summary>
    public async Task<T> ScalarAsync<T>(string function, object? args)
    {
        var result = await _client.Postgrest.Rpc<T>(function, args ?? NoArgs).ConfigureAwait(false);
        return result!;
    }

    /// <summary>调用无返回值的函数。</summary>
    public Task ExecuteAsync(string function, object? args)
        => _client.Postgrest.Rpc(function, args ?? NoArgs);
}
