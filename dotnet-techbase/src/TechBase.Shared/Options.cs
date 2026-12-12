namespace TechBase.Shared;

public sealed class AppOptions
{
    public const string Section = "App";

    public int Port { get; set; } = 5000;
    public string TenantHeader { get; set; } = "X-Tenant";

    /// <summary>首次登录自动建本地成员投影与 sys_user（仅当 Organization 已映射到租户时）。</summary>
    public bool AutoProvisionMembers { get; set; } = true;

    /// <summary>自动建档时授予的角色 code。</summary>
    public string DefaultRoleCode { get; set; } = "SALES";

    public string ModelsDir { get; set; } = "models";
    public string MigrationsDir { get; set; } = "migrations";
    public string FrontendDist { get; set; } = "../frontend/dist";
    public int MaxPageSize { get; set; } = 200;
}

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>业务连接：运行时 SET LOCAL ROLE authenticated，受 RLS 约束。</summary>
    public string App { get; set; } = string.Empty;

    /// <summary>管理连接：迁移、种子、租户解析与自动建档使用，绕过 RLS。</summary>
    public string Admin { get; set; } = string.Empty;

    /// <summary>
    /// App / Admin 留空时，用这些部件 + 口令拼出连接串。
    /// 业务对象在 schema <c>techbase</c>，库名固定 postgres（Supabase 镜像的 auth / storage schema 都在这个库）。
    /// </summary>
    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 54322;

    public string Name { get; set; } = "postgres";

    public string Username { get; set; } = "postgres";

    /// <summary>口令。留空则依次取环境变量 POSTGRES_PASSWORD、底座栈 .env 里的同名键。</summary>
    public string? Password { get; set; }

    /// <summary>底座栈 .env 的文件名（从当前目录与程序目录向上找）。</summary>
    public string EnvFile { get; set; } = ".env";

    public bool MigrateOnStartup { get; set; } = true;
    public int CommandTimeoutSeconds { get; set; } = 30;
}

public sealed class SupabaseOptions
{
    public const string Section = "Supabase";

    /// <summary>网关地址（nginx 剥 /rest/v1 前缀）；SDK 与业务一律走这里，不直连 PostgREST 8001。</summary>
    public string Url { get; set; } = "http://localhost:8000";

    /// <summary>anon key。留空则依次取环境变量 ANON_KEY、底座栈 .env 里的同名键。</summary>
    public string? AnonKey { get; set; }

    /// <summary>业务 schema。租户边界由 techbase.current_tenant_id() + RLS 兜底。</summary>
    public string Schema { get; set; } = "techbase";

    /// <summary>租户选择请求头。数据库侧固定读 x-tenant（见 migrations/003），改名要同步改库。</summary>
    public string TenantHeader { get; set; } = "X-Tenant";

    public string EnvFile { get; set; } = ".env";

    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>keycloak | local（local 仅用于本地开发与冒烟测试）。</summary>
    public string Mode { get; set; } = AuthModes.Keycloak;

    public string Authority { get; set; } = string.Empty;
    public string Audience { get; set; } = "techbase-api";
    public bool RequireHttpsMetadata { get; set; }

    /// <summary>
    /// 本地模式（Auth:Mode=local）的签名密钥。留空则依次取环境变量 JWT_SECRET、底座栈 .env 里的同名键 ——
    /// 必须与 PostgREST 合并 JWKS 里的 oct 密钥同源，否则本地 token 过不了 PostgREST。
    /// 不要把真实密钥写进 appsettings.json。
    /// </summary>
    public string? LocalSecret { get; set; }

    /// <summary>底座栈 .env 的文件名（从当前目录与程序目录向上找）。</summary>
    public string EnvFile { get; set; } = ".env";

    public int LocalTokenLifetimeMinutes { get; set; } = 480;
}

public sealed class AiOptions
{
    public const string Section = "Ai";

    public bool Enabled { get; set; } = true;

    /// <summary>ai_config 表为空时的兜底配置（仅开发用，生产走界面配置）。</summary>
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public int MaxTokens { get; set; } = 81920;

    public int MaxRows { get; set; } = 200;
    public int SqlTimeoutSeconds { get; set; } = 10;
    public int MaxToolRounds { get; set; } = 4;

    /// <summary>AI 对话是否可调用写行为。默认 false：写操作引导用户去固定页面。</summary>
    public bool AllowWriteBehaviors { get; set; }
}

public sealed class McpOptions
{
    public const string Section = "Mcp";

    /// <summary>MCP 是否暴露写行为工具。默认 false（只读）。</summary>
    public bool AllowWriteBehaviors { get; set; }

    /// <summary>服务身份：Keycloak sub。stdio 模式下没有用户 token，必须显式指定。</summary>
    public string Subject { get; set; } = string.Empty;
    public string Username { get; set; } = "mcp";

    /// <summary>固定租户 alias；留空则要求环境变量 TECHBASE_TENANT。</summary>
    public string Tenant { get; set; } = string.Empty;

    /// <summary>
    /// 走 PostgREST 必须有 Keycloak access token：stdio 模式下用 password grant 自取并缓存。
    /// 也可以直接给环境变量 TECHBASE_MCP_TOKEN（已签发的 token，优先）。
    /// </summary>
    public string Authority { get; set; } = "http://localhost:8081/realms/techbase";

    public string ClientId { get; set; } = "techbase-spa";

    /// <summary>服务账号口令。留空取环境变量 TECHBASE_MCP_PASSWORD；不写进代码或文档。</summary>
    public string? Password { get; set; }

    /// <summary>必须含 organization，否则 token 里没有 Org claim，租户解析不出来。</summary>
    public string Scope { get; set; } = "openid profile email organization";
}
