using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Shared;

namespace TechBase.Api.Security;

/// <summary>统一响应信封。所有端点都通过它返回，前端只认 success/message/data。</summary>
public static class ApiResults
{
    public static IResult Ok(object? data = null, string message = "ok")
        => Results.Json(new ApiResult<object?>(true, message, data, null, null));

    public static IResult Fail(string message, string? errorCode = null, int statusCode = 200)
        => Results.Json(new ApiResult<object?>(false, message, null, errorCode, null), statusCode: statusCode);
}

/// <summary>端点元数据：声明该端点需要的权限码，由 TenantDbFilter 统一校验。</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequirePermissionAttribute(string code) : Attribute
{
    public string Code { get; } = code;
}

public static class EndpointSecurityExtensions
{
    public static RouteHandlerBuilder RequirePermission(this RouteHandlerBuilder builder, string code)
        => builder.WithMetadata(new RequirePermissionAttribute(code));

    public static RouteGroupBuilder RequirePermission(this RouteGroupBuilder builder, string code)
        => builder.WithMetadata(new RequirePermissionAttribute(code));

    private const string IdentityKey = "techbase.identity";
    private const string UserKey = "techbase.user";
    private const string DbOpenerKey = "techbase.db.opener";
    private const string DataKey = "techbase.data";

    public static void SetIdentity(this HttpContext context, RequestIdentity identity)
        => context.Items[IdentityKey] = identity;

    public static RequestIdentity? GetIdentity(this HttpContext context)
        => context.Items.TryGetValue(IdentityKey, out var value) ? value as RequestIdentity : null;

    public static void SetUser(this HttpContext context, UserContext user)
        => context.Items[UserKey] = user;

    public static UserContext? GetUser(this HttpContext context)
        => context.Items.TryGetValue(UserKey, out var value) ? value as UserContext : null;

    /// <summary>
    /// 登记 Npgsql 租户会话的懒开器（由 <see cref="TenantDbFilter"/> 装上）。
    /// 绝大多数请求不会用到它 —— 只有 AI 只读 SQL 会真的建连接。
    /// </summary>
    public static void SetDbOpener(this HttpContext context, Func<CancellationToken, Task<DbSession>> opener)
        => context.Items[DbOpenerKey] = opener;

    /// <summary>
    /// 取 Npgsql 租户会话：第一次调用时才建连接，同一请求内复用，由过滤器统一释放。
    /// 业务代码请用 <see cref="GetData"/>，只有 AI 只读 SQL 才该走这里。
    /// </summary>
    public static Task<DbSession> GetDbAsync(this HttpContext context, CancellationToken cancellationToken)
        => context.Items.TryGetValue(DbOpenerKey, out var value) && value is Func<CancellationToken, Task<DbSession>> opener
            ? opener(cancellationToken)
            : throw new InvalidOperationException("当前端点没有可用的 Npgsql 租户会话（公开端点不应访问数据库）。");

    public static void SetData(this HttpContext context, TenantData data)
        => context.Items[DataKey] = data;

    /// <summary>业务数据会话：读走 PostgREST，写走 SQL 函数 + RPC。</summary>
    public static TenantData GetData(this HttpContext context)
        => context.Items.TryGetValue(DataKey, out var value) && value is TenantData data
            ? data
            : throw new InvalidOperationException("当前端点没有业务数据会话（公开端点不应访问数据库）。");
}

/// <summary>
/// 打开数据会话、加载本地用户与权限，并校验端点声明的权限码。
/// 做成一个过滤器而不是两个，是为了保证顺序确定：先有会话和用户，才能判权限。
///
/// 只开 <see cref="TenantData"/>（SDK/PostgREST）。Npgsql 租户会话是**懒开**的：
/// 仅当端点真的调 <see cref="EndpointSecurityExtensions.GetDbAsync"/>（AI 只读 SQL）时才建连接，
/// 其它请求一条 Npgsql 连接都不占。
/// </summary>
public sealed class TenantDbFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var identity = http.GetIdentity();
        if (identity is null)
        {
            // 公开端点（health / 本地登录）
            return await next(context).ConfigureAwait(false);
        }

        var services = http.RequestServices;
        var factory = services.GetRequiredService<DbSessionFactory>();
        var supabase = services.GetRequiredService<SupabaseClientFactory>();
        var identityService = services.GetRequiredService<IdentityService>();

        var data = new TenantData(supabase.Create(identity));

        DbSession? db = null;
        http.SetDbOpener(async ct =>
        {
            db ??= await factory.OpenTenantAsync(identity, ct).ConfigureAwait(false);
            return db;
        });

        try
        {
            var user = await identityService.LoadUserAsync(data, identity, http.RequestAborted).ConfigureAwait(false);
            http.SetData(data);
            http.SetUser(user);

            var endpoint = http.GetEndpoint();
            var required = endpoint?.Metadata.GetOrderedMetadata<RequirePermissionAttribute>() ?? [];
            foreach (var permission in required)
            {
                if (!user.Has(permission.Code))
                {
                    return ApiResults.Fail("无权限执行该操作", ErrorCodes.Forbidden, 403);
                }
            }

            var result = await next(context).ConfigureAwait(false);
            if (db is not null && db.HasTransaction)
            {
                await db.CommitAsync(http.RequestAborted).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
