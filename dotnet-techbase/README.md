# dotnet-techbase

技术底座：**.NET 10 + 自托管 Supabase（Postgres / PostgREST / Studio / nginx 网关）+ Keycloak + MCP**。
业务对象全部落在独立 schema `techbase`，租户边界由数据库 RLS 兜底。

## 1. 栈坐标

| 组件 | 地址 | 说明 |
| --- | --- | --- |
| API 网关（nginx） | `http://localhost:8000` | `/rest/v1/*` 剥前缀后转 PostgREST，其余转 Studio。**SDK 与业务一律走这里** |
| PostgREST 直连口 | `http://127.0.0.1:8001` | 仅调试用 |
| Studio | `http://localhost:8000`（经网关）/ `http://localhost:3000` | |
| Keycloak | `http://localhost:8081` | realm `techbase`；管理口 `127.0.0.1:9000` |
| Postgres | `127.0.0.1:54322` | `docker exec -it techbase-db psql -U postgres -d postgres` |
| 后端 API | `http://localhost:5000` | `dotnet run --project src/TechBase.Api` |
| MCP（stdio） | — | `dotnet run --project src/TechBase.Mcp` |

栈里**没有** GoTrue / Storage / Realtime / Functions / Supavisor / 日志栈：身份只有 Keycloak，
数据面只有 PostgREST。`/rest/v1` 前缀由网关剥掉 —— PostgREST 的 `PGRST_DB_ROOT_SPEC`
不是路径前缀（它是「覆盖根路径 OpenAPI 响应的函数名」），配成 `/rest/v1` 会直接 PGRST125。

## 2. 数据访问约定（Supabase .NET SDK 8.17.0）

业务路径**不直连 Npgsql**：

- **读** → SDK `Table<T>()`（typed model + 过滤器 + `Count(CountType.Exact)` 分页）；
  PostgREST 表达不了的（JOIN / 递归 CTE / 聚合）收成 **`security_invoker` 视图**或读函数。
- **写** → **SQL 函数 + RPC**（`TenantData.ScalarAsync / ExecuteAsync`），表级
  `insert/update/delete` 从 `authenticated` 收回。Agent / 客户端改不了表，只能调受校验的函数。
- **管理路径**（迁移、种子、租户解析与自动建档）保留 Npgsql 管理连接 —— 它们跨租户写，
  函数化等于在库里开「指定任意 tenant_id 写入」的口子。
- **AI 只读 SQL** 是唯一保留 Npgsql **租户**连接的例外（任意 SELECT 没有 PostgREST 等价物），
  由 `ReadOnlySqlGuard` 白名单 + 强制 LIMIT + 语句超时兜底。这条连接是**懒开**的：
  HTTP 侧由 `TenantDbFilter` 装一个 opener（`GetDbAsync`），MCP 侧由 `McpCallContext.OpenDbAsync`，
  只有真的执行只读 SQL 才建连接，其它请求一条 Npgsql 租户连接都不占。

响应口径（别随手改，前端按这个消费）：

- jsonb 列（如 `renders`）输出为 **JSON 数组/对象**，不是 JSON 文本 —— 前端直接 `.map(...)`；
- `timestamptz` 列一律 **UTC**（`…Z`）：模型上挂了 `UtcDateTimeConverter`，
  否则 System.Text.Json 会把 `+00:00` 解析成本地偏移再吐出去，前端表格里显示的时间就变了。

每请求一个 SDK 客户端（`SupabaseClientFactory`）：

```csharp
new Supabase.Client(gatewayUrl, anonKey, new SupabaseOptions
{
    Schema = "techbase",
    AutoConnectRealtime = false,
    AutoRefreshToken = false,
    HttpClient = <按租户缓存、注入了 X-Tenant 的 HttpClient>,
    ThirdPartyAccessToken = _ => Task.FromResult<string?>(identity.AccessToken),
});
```

- `apikey` 用 anon key；身份用 Keycloak access token（`role=authenticated` claim 由 client scope
  `supabase-claims` 硬编码注入）；租户边界由 `techbase.current_tenant_id()` + RLS 判定。
- ⚠️ **租户头必须自己注入**：`SupabaseOptions.Headers` 不会转发到 Postgrest 客户端
  （实测 `Postgrest.Options.Headers` 为空），所以 `X-Tenant` 由工厂的 `DelegatingHandler` 加。
- 事务语义变了：PostgREST 每个请求独立提交，**没有跨调用事务**。凡「必须原子」的多表写都收成
  单个数据库函数。

错误处理：服务里**不 catch** `PostgrestException`；数据库函数里的 `raise exception`
（SQLSTATE `P0001`）是业务校验，由 `PostgrestErrors` 翻成 `BusinessException`，
API 中间件统一回 `success=false`（沿用底座约定，不改 HTTP 状态）。

### 本地模式（`Auth:Mode=local`）

本地登录**同样走 SDK**：`LocalTokenIssuer` 用底座栈的 `JWT_SECRET`
（解析顺序：配置 `Auth:LocalSecret` → 环境变量 `JWT_SECRET` → 栈 `.env`）签发 HS256 token，
并带 `role=authenticated` claim —— PostgREST 认这份 token 并切到 `authenticated` 角色。
于是登录后的用户档案 / 菜单 / 审计与 Keycloak 模式走同一条链路（`TenantData` + RPC），
不再开 Npgsql 租户会话。

- 凭据校验（`sys_user.password_hash`）发生在签发 token 之前，那时还没有身份，仍走**管理连接**；
- 租户选择靠 `X-Tenant`：本地登录把它写进 `RequestIdentity`，工厂按租户注入请求头；
- token **不能带 `kid`**（PostgREST 只按 `JWT_SECRET` 验 HS256）；去掉 `role` claim 会 401；
- `organization` claim 必须是 JSON **对象**（与 Keycloak 的 organization mapper 同形）。
  写成 JSON 字符串时库里 `org_ids` 为空，「Organization claim 必须覆盖该租户」这条硬边界会**静默失效**
  —— 所以签发时用 `JsonClaimValueTypes.Json`，不要拿普通字符串 claim 塞 JSON 文本；
- `appsettings.json` 里不硬编码签名密钥或数据库口令，一律从环境 / 栈 `.env` 解析。

## 3. 租户选择（X-Tenant）

1 个 Keycloak Organization = 1 个账套（`techbase.tenants` 一行），靠 `tenants.keycloak_org_id` 关联。

`techbase.current_tenant_id()` 的解析顺序：

1. token 的 `tenant_id` claim（后端 Npgsql 会话注入）或 **`X-Tenant` 请求头**（PostgREST 路径，
   可填租户 id / 租户 code / Organization alias）；
2. 恰好一个 Organization claim 时自动选中；
3. 没有 Org claim 时，该 subject 全局只有一条成员关系才回落。

两条硬边界，任一不满足就返回 NULL、由 RLS 拒绝（**不回落默认账套**）：

- 有 Organization claim 时，候选租户必须由这些 Org 映射而来；
- `tenant_members` 里必须有 `(tenant_id, sub)` 投影。

请求头只是「这次请求用哪个账套」的选择，**不是授权** —— 边界仍然在库里判定。

## 4. 写面收口约定

每个写函数都满足（样板见 `migrations/003_sdk_api_core.sql`）：

- `security definer` + `set search_path = techbase, public, pg_temp`；
- 租户只用 `techbase.current_tenant_id()`，**不接受客户端传 tenant_id**；
- **函数内显式 `tenant_id = v_tid` 过滤** —— 表 owner 是超级用户，RLS 对它不生效，
  不显式过滤就是跨租户写；
- 参数用多个具名参数（不要单个 jsonb —— PostgREST 会把整个请求体当成那一个参数）；
- 业务校验 `raise exception '<中文文案>'`；
- `revoke all on function ... from public, anon` + `grant execute ... to authenticated`
  （函数默认 `PUBLIC EXECUTE`，不收就等于对 anon 开放）；
- 迁移可重复执行，末尾 `notify pgrst, 'reload schema'`（否则 PostgREST schema cache 不更新，
  新函数/新表会 404）。

收口必须同时 `revoke insert, update, delete on techbase.<表> from authenticated, anon` ——
只加函数不收权限等于没收口。

`migrations/008_final_lockdown.sql` 是最终扫底：表 / 视图的写权限（含 `truncate / references /
trigger`）、序列 `USAGE`、函数 `PUBLIC` / `anon` 的 `EXECUTE` 一次收净，只按 API 面白名单给
`authenticated` 放 `EXECUTE`；末尾带断言 —— **还留任何可写对象就直接 `raise exception`**，
所以「收口没做完」不会悄悄过去。

## 5. 函数清单（`techbase.fn_*`）

| 域 | 函数 |
| --- | --- |
| 身份 / 租户 | `current_tenant_id` `request_headers` `request_tenant_hint` `my_tenants` `fn_user_permissions` |
| 系统管理 | `fn_role_create/update/delete/assign_permissions/assign_resources`、`fn_user_create/update/delete/assign_roles/reset_password`、`fn_permission_create/update/delete`、`fn_resource_create/update/delete` |
| 流程 | `fn_flow_definition_create/update/publish`、`fn_flow_start/complete/return/transfer/urge/terminate`、`fn_flow_assignee`（读，invoker） |
| 客户 | `fn_customer_create_draft/update_draft/submit/withdraw/sync_status` |
| AI / 审计 | `fn_ai_config_upsert` `fn_ai_session_create` `fn_ai_message_append` `fn_audit_log` |

内部助手 `fn_flow_apply_ops` / `fn_flow_project_status` 只在其它 `security definer` 函数里被调用
（以 owner 身份执行），**不给调用方 EXECUTE** —— 客户端改不了表，也调不到半成品函数。

读面除函数外还有 `security_invoker` 视图：`v_customer_applications` `v_customer_requests`
`v_flow_instances` `v_flow_tasks` `v_workbench_todo` `v_workbench_done`。

## 6. MCP（stdio）

stdio 拿不到用户 token，而 PostgREST 必须有 token 才能过 RLS，所以 MCP 自带 token 通道
（`KeycloakTokenProvider`）：

- 优先用环境变量 `TECHBASE_MCP_TOKEN`（已签发的 token）；
- 否则用 `Mcp:Username` + `Mcp:Password`（或环境变量 `TECHBASE_MCP_PASSWORD`）走 password grant
  自取并缓存；`Mcp:Scope` 必须含 `organization`，否则租户解析不出来；
- 租户用 `Mcp:Tenant` 或 `TECHBASE_TENANT` 指定。

写行为默认关闭（`Mcp:AllowWriteBehaviors=false`）。注意迁到 RPC 后每次调用自带提交，
不再有「工具调用结束统一提交/回滚」的语义。

## 7. 常用命令

```bash
# 起栈 / 校验 Keycloak / 迁移 + 种子（Git Bash）
./scripts/start-stack.sh
./scripts/bootstrap-keycloak.sh
dotnet run --project src/TechBase.Api -- seed-tenant --code acme --name ACME \
  --org-id <keycloak-org-uuid> --org-alias acme \
  --member <sub>:<username>:<roleCode>

# 栈冒烟：SDK → 网关 → PostgREST → RLS，并打印数据库侧看到的 X-Tenant 解析结果
dotnet run --project src/TechBase.Api -- probe-stack --token <keycloak-access-token> --tenant acme

# 编译 / 单测（要求 0 warning / 0 error）
dotnet build TechBase.slnx -v q --nologo
dotnet test  TechBase.slnx -v q --nologo
```

迁移文件在 `migrations/`，按序号执行，由 `MigrationRunner` 在启动时应用（已应用的记在
`techbase.schema_migrations`）：

| 文件 | 内容 |
| --- | --- |
| `000_supabase_compat` | Supabase 兼容层（`auth.jwt()` / `auth.uid()` 等桩） |
| `001_init_techbase` | 表结构（租户 / 用户 / 角色 / 权限 / 资源 / 流程 / 客户 / AI / 审计） |
| `002_rls_tenancy` | RLS + 多租户（`current_tenant_id()` 初版） |
| `003_sdk_api_core` | `X-Tenant` 租户选择（修 `tenant_id` claim 语义）+ `fn_user_permissions` + 角色写函数 |
| `004_system_write_api` | 用户 / 权限 / 资源写函数 + 定向收口 |
| `005_flow_api` | 流程定义与实例写函数（动作序列 `p_ops` 一次落地）+ 工作台视图 |
| `006_ai_api` | AI 配置 / 会话 / 消息 + `fn_audit_log` |
| `007_customer_api` | 客户申请写函数 + 客户视图 |
| `008_final_lockdown` | 写面最终扫底 + 断言 |
| `009_ai_audit_semantics` | `fn_ai_message_append` 恢复「只有助手消息刷新 updated_at」；`fn_audit_log` 审计身份由 token 解析（不再采信调用方传的用户） |

## 8. 目录

```
docker-compose.yml / infra/      底座栈（Postgres / PostgREST / meta / Studio / nginx / Keycloak）
migrations/                      数据库迁移（唯一改表结构的入口）
src/TechBase.Data/               数据层：DbSession（管理/AI）、SupabaseClientFactory、TenantData、表模型
src/TechBase.Core/               业务：Services / Flow / Security / Ai / Capabilities / Ontology
src/TechBase.Api/                HTTP 端点、租户中间件、统一响应与异常收口
src/TechBase.Mcp/                MCP stdio 服务
tests/TechBase.Tests/            单测
```
