using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using TechBase.Api.Endpoints;
using TechBase.Api.Hosting;
using TechBase.Api.Security;
using TechBase.Core.Ai;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Core.Services;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;

// seed-tenant / probe-stack 是 CLI 模式：不把 --code/--org-id 之类交给配置解析（会抛 FormatException）
var isSeedCommand = args.Length > 0 && args[0] == "seed-tenant";
var isProbeCommand = args.Length > 0 && args[0] == "probe-stack";
var builder = WebApplication.CreateBuilder(isSeedCommand || isProbeCommand ? Array.Empty<string>() : args);

builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.Section));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.Section));
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.Section));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection(AiOptions.Section));
builder.Services.Configure<McpOptions>(builder.Configuration.GetSection(McpOptions.Section));

var appOptions = builder.Configuration.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
var authOptions = builder.Configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
var databaseOptions = builder.Configuration.GetSection(DatabaseOptions.Section).Get<DatabaseOptions>() ?? new DatabaseOptions();
var localMode = string.Equals(authOptions.Mode, AuthModes.Local, StringComparison.OrdinalIgnoreCase);

var modelsDir = PathResolver.ResolveDirectory(appOptions.ModelsDir, "models");
var migrationsDir = PathResolver.ResolveDirectory(appOptions.MigrationsDir, "migrations");
var frontendDist = PathResolver.ResolveDirectory(appOptions.FrontendDist, "frontend/dist");

builder.WebHost.UseUrls($"http://0.0.0.0:{appOptions.Port}");

builder.Services.AddSingleton<DbSessionFactory>();
builder.Services.AddSingleton<SupabaseClientFactory>();
builder.Services.AddSingleton<MigrationRunner>();
builder.Services.AddSingleton(_ => OntologyRegistry.Load(modelsDir));
builder.Services.AddSingleton<IdentityService>();
builder.Services.AddSingleton<ICapabilityRegistry, CapabilityRegistry>();
builder.Services.AddSingleton<SeedService>();
builder.Services.AddSingleton<LocalTokenIssuer>();
builder.Services.AddTechBaseAi();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.RequireHttpsMetadata = authOptions.RequireHttpsMetadata;

        if (localMode)
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = "techbase-local",
                ValidateAudience = true,
                ValidAudience = authOptions.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(LocalTokenSecret.Resolve(authOptions))),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(1),
                NameClaimType = "preferred_username",
            };
        }
        else
        {
            options.Authority = authOptions.Authority;
            options.Audience = authOptions.Audience;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateAudience = true,
                ValidAudience = authOptions.Audience,
                NameClaimType = "preferred_username",
            };
        }

        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = 401;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(
                    new ApiResult<object?>(false, "未登录或登录已过期", null, ErrorCodes.AuthInvalid, null));
            },
            OnForbidden = async context =>
            {
                context.Response.StatusCode = 403;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(
                    new ApiResult<object?>(false, "无权限执行该操作", null, ErrorCodes.Forbidden, null));
            },
        };
    });

builder.Services.AddAuthorization();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    options.SerializerOptions.DictionaryKeyPolicy = null;
    options.SerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
});

builder.Services.AddCors(options => options.AddPolicy("frontend", policy => policy
    .SetIsOriginAllowed(_ => true)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

var app = builder.Build();

if (databaseOptions.MigrateOnStartup)
{
    var runner = app.Services.GetRequiredService<MigrationRunner>();
    var applied = await runner.RunAsync(migrationsDir);
    app.Logger.LogInformation("迁移完成，新应用 {Count} 个；模型目录 {Models}；前端 {Frontend}", applied, modelsDir, frontendDist);
}

if (isSeedCommand)
{
    await RunSeedAsync(app, args);
    return;
}

if (isProbeCommand)
{
    await RunProbeAsync(app, args);
    return;
}

app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseRouting();
app.UseCors("frontend");
app.UseAuthentication();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseAuthorization();

var api = app.MapGroup("/api").AddEndpointFilter<TenantDbFilter>();
api.MapAuthEndpoints(localMode);
api.MapSystemEndpoints();
api.MapFlowEndpoints();
api.MapWorkbenchEndpoints();
api.MapCustomerEndpoints();
api.MapMetaEndpoints();
api.MapAiEndpoints();
api.Map("/{**rest}", () => ApiResults.Fail("接口不存在", ErrorCodes.NotFound, 404));

app.MapFrontend(frontendDist);

app.Run();

async Task RunSeedAsync(WebApplication app, string[] args)
{
    string? Option(string name)
    {
        var index = Array.IndexOf(args, "--" + name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    var code = Option("code") ?? throw new InvalidOperationException("缺少 --code");
    var name = Option("name") ?? code;
    var orgId = Guid.TryParse(Option("org-id"), out var parsed) ? parsed : (Guid?)null;
    var orgAlias = Option("org-alias");

    var seed = app.Services.GetRequiredService<SeedService>();
    var tenantId = await seed.EnsureTenantAsync(code, name, orgId, orgAlias);
    var result = await seed.SeedTenantAsync(tenantId);

    var adminSubject = Option("admin-sub");
    if (!string.IsNullOrWhiteSpace(adminSubject))
    {
        await seed.EnsureMemberAsync(
            tenantId,
            adminSubject,
            Option("admin-username") ?? adminSubject,
            Option("admin-email"),
            Option("admin-name"),
            "ADMIN");
    }

    // --member <sub>:<username>:<roleCode>，可重复：把 Keycloak 用户绑定到租户并授予角色
    var provisioned = new JsonArray();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] != "--member" || i + 1 >= args.Length)
        {
            continue;
        }

        var parts = args[i + 1].Split(':', 3);
        if (parts.Length < 2)
        {
            throw new InvalidOperationException("--member 格式应为 <sub>:<username>[:<roleCode>]");
        }

        var roleCode = parts.Length == 3 ? parts[2] : appOptions.DefaultRoleCode;
        await seed.ProvisionMemberAsync(tenantId, parts[0], parts[1], null, parts[1], roleCode);
        provisioned.Add(new JsonObject
        {
            ["subject"] = parts[0],
            ["username"] = parts[1],
            ["role"] = roleCode,
        });
    }

    var summary = new JsonObject
    {
        ["tenant_id"] = result.TenantId,
        ["code"] = result.Code,
        ["roles"] = result.Roles,
        ["permissions"] = result.Permissions,
        ["resources"] = result.Resources,
        ["users"] = result.Users,
        ["admin_member"] = adminSubject is null ? null : JsonValue.Create(adminSubject),
        ["provisioned_members"] = provisioned,
    };

    Console.WriteLine(summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}

/// <summary>
/// 栈冒烟：用一个 Keycloak access token 走一遍 SDK → 网关 → PostgREST → RLS，
/// 并打印数据库侧看到的 X-Tenant 解析结果（证明租户头真的发出去了）。
/// 用法：dotnet run --project src/TechBase.Api -- probe-stack --token &lt;jwt&gt; [--tenant acme]
/// </summary>
async Task RunProbeAsync(WebApplication app, string[] args)
{
    string? Option(string name)
    {
        var index = Array.IndexOf(args, "--" + name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    var token = Option("token") ?? Environment.GetEnvironmentVariable("TECHBASE_PROBE_TOKEN");
    if (string.IsNullOrWhiteSpace(token))
    {
        throw new InvalidOperationException("需要 --token 或环境变量 TECHBASE_PROBE_TOKEN（Keycloak access token）。");
    }

    var tenant = Option("tenant") ?? Environment.GetEnvironmentVariable("TECHBASE_TENANT");
    var claimsJson = JwtPayload.Decode(token)
                     ?? throw new InvalidOperationException("token 不是合法 JWT。");
    var subject = JwtPayload.ReadClaim(claimsJson, "sub")
                  ?? throw new InvalidOperationException("token 缺少 sub。");

    var identity = new RequestIdentity
    {
        Subject = subject,
        Username = JwtPayload.ReadClaim(claimsJson, "preferred_username"),
        ClaimsJson = claimsJson,
        AccessToken = token,
        TenantAlias = tenant,
    };

    var data = new TenantData(app.Services.GetRequiredService<SupabaseClientFactory>().Create(identity));

    var hint = await data.CallAsync<RequestTenantHintRow>("request_tenant_hint", null);
    var tenants = await data.CallAsync<MyTenantRow>("my_tenants", null);
    var roles = await data.Table<SysRoleRow>().Select("id,code").Get();

    var summary = new JsonObject
    {
        ["subject"] = subject,
        ["tenant_header"] = tenant,
        ["db_seen_tenant_hint"] = new JsonArray(hint.Select(h => new JsonObject
        {
            ["id"] = h.Id?.ToString(),
            ["alias"] = h.Alias,
        }).ToArray()),
        ["my_tenants"] = new JsonArray(tenants.Select(t => new JsonObject
        {
            ["code"] = t.Code,
            ["org_alias"] = t.KeycloakOrgAlias,
            ["app_role"] = t.AppRole,
        }).ToArray()),
        ["visible_roles"] = roles.Models.Count,
    };

    Console.WriteLine(summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}
