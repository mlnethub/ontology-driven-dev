using TechBase.Api.Security;
using TechBase.Core.Ai;
using TechBase.Core.Capabilities;
using TechBase.Core.Security;
using TechBase.Shared;

namespace TechBase.Api.Endpoints;

public static class AuthEndpoints
{
    public sealed record LoginRequest(string? Username, string? Password);

    public static void MapAuthEndpoints(this RouteGroupBuilder api, bool localMode)
    {
        api.MapGet("/health", () => ApiResults.Ok(new Dictionary<string, object?> { ["name"] = "dotnet-techbase" }));

        api.MapGet("/auth/tenants", async (HttpContext context, IdentityService identityService, CancellationToken ct) =>
        {
            var identity = context.GetIdentity();
            if (identity is null)
            {
                return ApiResults.Fail("未登录", ErrorCodes.AuthInvalid, 401);
            }

            var tenants = await identityService.ListTenantsAsync(identity.Subject, ct).ConfigureAwait(false);
            return ApiResults.Ok(tenants.Select(tenant => new Dictionary<string, object?>
            {
                ["id"] = tenant.Id,
                ["code"] = tenant.Code,
                ["name"] = tenant.Name,
                ["alias"] = tenant.OrgAlias ?? tenant.Code,
                ["app_role"] = tenant.AppRole,
            }).ToList());
        });

        api.MapGet("/auth/info", async (HttpContext context, CancellationToken ct) =>
        {
            var user = context.GetUser()!;
            var menus = await MenuService.BuildMenusAsync(context.GetData(), user, ct).ConfigureAwait(false);
            return ApiResults.Ok(BuildInfoPayload(user, menus));
        });

        api.MapPost("/auth/logout", async (HttpContext context, CancellationToken ct) =>
        {
            var user = context.GetUser();
            await TechBase.Core.Services.AuditService
                .WriteAsync(context.GetData(), user?.UserId, user?.Username, "LOGOUT", null, ct)
                .ConfigureAwait(false);
            return ApiResults.Ok();
        });

        if (localMode)
        {
            MapLocalLogin(api);
        }
    }

    private static void MapLocalLogin(RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", async (
            LoginRequest? body,
            HttpContext context,
            Data.DbSessionFactory factory,
            Data.SupabaseClientFactory supabase,
            LocalTokenIssuer issuer,
            IdentityService identityService,
            CancellationToken ct) =>
        {
            if (body is null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
            {
                return ApiResults.Fail("用户名或密码不能为空", ErrorCodes.AuthInvalid);
            }

            var subject = $"local:{body.Username}";
            var tenantHeader = context.Request.Headers["X-Tenant"].ToString();

            await using var admin = await factory.OpenAdminAsync(ct).ConfigureAwait(false);
            var memberships = await admin.QueryRowsAsync(
                """
                select t.id, t.code, t.keycloak_org_id, t.keycloak_org_alias
                from techbase.tenants t
                join techbase.tenant_members tm on tm.tenant_id = t.id
                where tm.subject = @subject and t.status = 1
                order by t.code
                """,
                new { subject },
                ct).ConfigureAwait(false);

            if (memberships.Count == 0)
            {
                return ApiResults.Fail("用户名或密码错误", ErrorCodes.AuthFailed);
            }

            var selected = string.IsNullOrWhiteSpace(tenantHeader)
                ? memberships.Count == 1 ? memberships[0] : null
                : memberships.FirstOrDefault(m =>
                    string.Equals(Convert.ToString(m["keycloak_org_alias"]), tenantHeader, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Convert.ToString(m["code"]), tenantHeader, StringComparison.OrdinalIgnoreCase));

            if (selected is null)
            {
                return ApiResults.Fail(
                    "该账号属于多个租户，请通过 X-Tenant 指定：" + string.Join("、", memberships.Select(m => Convert.ToString(m["keycloak_org_alias"]) ?? Convert.ToString(m["code"]))),
                    ErrorCodes.TenantUnresolved);
            }

            var tenantId = (Guid)selected["id"]!;
            var userRow = await admin.QueryRowAsync(
                "select id, username, password_hash, real_name, status from techbase.sys_user where tenant_id = @tenantId and username = @username",
                new { tenantId, username = body.Username },
                ct).ConfigureAwait(false);

            if (userRow is null
                || Convert.ToInt32(userRow["status"]) != 1
                || !PasswordHasher.Verify(body.Password, userRow["password_hash"] as string))
            {
                return ApiResults.Fail("用户名或密码错误", ErrorCodes.AuthFailed);
            }

            var orgId = selected["keycloak_org_id"] as Guid?;
            var orgAlias = Convert.ToString(selected["keycloak_org_alias"]);
            var realName = userRow["real_name"] as string;

            var claimsJson = System.Text.Json.Nodes.JsonObject.Parse(
                System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["sub"] = subject,
                    ["preferred_username"] = body.Username,
                    ["name"] = realName ?? body.Username,
                    ["organization"] = orgId is null || orgAlias is null
                        ? null
                        : new Dictionary<string, object?>
                        {
                            [orgAlias] = new Dictionary<string, object?> { ["id"] = orgId.Value.ToString() },
                        },
                }))?.ToJsonString() ?? "{}";

            var token = issuer.Issue(subject, body.Username!, realName, orgId, orgAlias);

            var identity = new Data.RequestIdentity
            {
                Subject = subject,
                Username = body.Username,
                RealName = realName,
                ClaimsJson = InjectTenant(claimsJson, tenantId),
                // 刚签发的本地 token：PostgREST 认它（HS256 + role=authenticated），所以登录后的
                // 用户/菜单/审计一律走 SDK，不再开 Npgsql 租户会话。
                AccessToken = token,
                TenantId = tenantId,
                TenantAlias = orgAlias,
            };

            var data = new Data.TenantData(supabase.Create(identity));
            var user = await identityService.LoadUserAsync(data, identity, ct).ConfigureAwait(false);
            var menus = await MenuService.BuildMenusAsync(data, user, ct).ConfigureAwait(false);
            await TechBase.Core.Services.AuditService.WriteAsync(data, user.UserId, user.Username, "LOGIN", null, ct)
                .ConfigureAwait(false);

            var payload = BuildInfoPayload(user, menus);
            payload["token"] = token;
            return ApiResults.Ok(payload);
        });
    }

    private static string InjectTenant(string claimsJson, Guid tenantId)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(claimsJson) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        node["tenant_id"] = tenantId.ToString();
        return node.ToJsonString();
    }

    private static Dictionary<string, object?> BuildInfoPayload(
        UserContext user,
        List<Dictionary<string, object?>> menus)
        => new()
        {
            ["user"] = new Dictionary<string, object?>
            {
                ["id"] = user.UserId,
                ["username"] = user.Username,
                ["real_name"] = user.RealName,
                ["actor_type"] = user.ActorType,
                ["roles"] = user.RoleCodes.ToList(),
            },
            ["permissions"] = user.Permissions.ToList(),
            ["menus"] = menus,
        };
}

public static class AiEndpoints
{
    public static void MapAiEndpoints(this RouteGroupBuilder api)
    {
        var ai = api.MapGroup("/ai");

        ai.MapGet("/config", async (HttpContext context, IAiConfigService config, CancellationToken ct)
            => ApiResults.Ok(await config.GetAsync(context.GetData(), ct).ConfigureAwait(false)))
            .RequirePermission("system:manage");

        ai.MapPut("/config", async (AiConfigUpdate input, HttpContext context, IAiConfigService config, CancellationToken ct) =>
        {
            await config.UpdateAsync(context.GetData(), input, context.GetUser()!.UserId, ct).ConfigureAwait(false);
            return ApiResults.Ok();
        }).RequirePermission("system:manage");

        ai.MapPost("/config/test", async (AiConfigUpdate? input, HttpContext context, IAiConfigService config, CancellationToken ct)
            => ApiResults.Ok(await config.TestAsync(context.GetData(), input, ct).ConfigureAwait(false)))
            .RequirePermission("system:manage");

        ai.MapGet("/sessions", async (HttpContext context, IChatSessionService sessions, CancellationToken ct)
            => ApiResults.Ok(await sessions.ListAsync(context.GetData(), context.GetUser()!.UserId, ct).ConfigureAwait(false)));

        ai.MapGet("/sessions/{id:long}/messages", async (long id, HttpContext context, IChatSessionService sessions, CancellationToken ct)
            => ApiResults.Ok(await sessions.MessagesAsync(context.GetData(), context.GetUser()!.UserId, id, ct).ConfigureAwait(false)));

        ai.MapPost("/chat", async (AiChatRequest request, HttpContext context, IAiChatService chat, CancellationToken ct) =>
        {
            var capabilityContext = new CapabilityContext
            {
                // 业务数据会话（PostgREST）；Npgsql 租户会话懒开，只有 AI 只读 SQL 才会建连接
                Data = context.GetData(),
                OpenDbAsync = token => context.GetDbAsync(token),
                Identity = context.GetIdentity()!,
                User = context.GetUser()!,
                Services = context.RequestServices,
                CancellationToken = ct,
            };

            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);

            try
            {
                await foreach (var chatEvent in chat.StreamAsync(request, capabilityContext, ct).ConfigureAwait(false))
                {
                    await SseWriter.WriteAsync(context.Response, chatEvent, ct).ConfigureAwait(false);
                }
            }
            catch (BusinessException ex)
            {
                // SSE 头已经发出去了，异常不能再交给 ExceptionHandlingMiddleware 写 JSON ——
                // 那会把连接掐断，前端只能显示「对话失败」。这里按流协议把业务话术吐完再正常收尾
                // （例如「请先在右上角配置大模型」），前端不用改。
                await SseWriter.WriteAsync(context.Response, ChatEvent.TextDelta(ex.Message), ct).ConfigureAwait(false);
                await SseWriter.WriteAsync(
                    context.Response,
                    ChatEvent.End(Guid.NewGuid().ToString(), "error"),
                    ct).ConfigureAwait(false);
            }

            return Results.Empty;
        });
    }
}

public static class SseWriter
{
    public static async Task WriteAsync(HttpResponse response, ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        var payload = chatEvent.Data.ToJsonString();
        await response.WriteAsync($"event: {chatEvent.Event}\ndata: {payload}\n\n", cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
