using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using TechBase.Core.Ai;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Services;
using TechBase.Data.Models;
using TechBase.Shared;

namespace TechBase.Mcp;

/// <summary>
/// MCP 工具集。工具不重新实现业务逻辑：全部转发到与 HTTP、AI 对话共用的能力层，
/// 因此「MCP 能做什么」与「前端能做什么」永远一致，且同样受权限码与租户 RLS 约束。
/// </summary>
[McpServerToolType]
public sealed class TechBaseTools(
    McpSession session,
    ReadOnlySqlExecutor sqlExecutor,
    McpOptionsAccessor optionsAccessor)
{
    [McpServerTool(Name = "list_capabilities")]
    [Description("列出当前身份可用的业务能力：id、名称、类型（query/behavior）、权限码、说明与入参 JSON Schema。调用 invoke_capability 前先看这里。")]
    public async Task<string> ListCapabilities(CancellationToken cancellationToken)
    {
        try
        {
            var (_, user) = await session.ResolveAsync(cancellationToken).ConfigureAwait(false);
            var available = session.Capabilities.ForUser(user, optionsAccessor.AllowWriteBehaviors);

            var payload = new JsonArray();
            foreach (var capability in available)
            {
                payload.Add(new JsonObject
                {
                    ["id"] = capability.Id,
                    ["name"] = capability.Name,
                    ["kind"] = capability.Kind.ToString().ToLowerInvariant(),
                    ["permission_code"] = capability.PermissionCode,
                    ["behavior_ref"] = capability.BehaviorRef,
                    ["description"] = capability.Description,
                    ["input_schema"] = capability.InputSchema.DeepClone(),
                });
            }

            return Ok(new JsonObject
            {
                ["user"] = user.Username,
                ["tenant"] = session.Ontology.Domain,
                ["write_behaviors_enabled"] = optionsAccessor.AllowWriteBehaviors,
                ["capabilities"] = payload,
            });
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "describe_ontology")]
    [Description("返回本体模型语义：业务对象与字段（含中文标签与物理表名）、行为、规则、流程、数据字典、菜单树。只读，不访问数据库。")]
    public Task<string> DescribeOntology()
    {
        var ontology = session.Ontology;
        var aggregates = new JsonArray();
        foreach (var aggregate in ontology.Aggregates.Values)
        {
            aggregates.Add(new JsonObject
            {
                ["id"] = aggregate.Id,
                ["name"] = aggregate.Name,
                ["alias"] = aggregate.Alias,
                ["table"] = aggregate.Table,
                ["description"] = aggregate.Description,
                ["lifecycle"] = ToArray(aggregate.Lifecycle),
                ["attributes"] = ToAttributes(aggregate.Attributes),
            });
        }

        var behaviors = new JsonArray();
        foreach (var behavior in ontology.Behaviors.Values)
        {
            behaviors.Add(new JsonObject
            {
                ["id"] = behavior.Id,
                ["name"] = behavior.Name,
                ["type"] = behavior.BehaviorType,
                ["target_aggregate"] = behavior.TargetAggregate,
                ["description"] = behavior.Description,
            });
        }

        var rules = new JsonArray();
        foreach (var rule in ontology.Rules.Values)
        {
            rules.Add(new JsonObject
            {
                ["id"] = rule.Id,
                ["name"] = rule.Name,
                ["type"] = rule.RuleType,
                ["expression"] = rule.Expression,
            });
        }

        var flows = new JsonArray();
        foreach (var flow in ontology.Flows.Values)
        {
            flows.Add(new JsonObject
            {
                ["id"] = flow.Id,
                ["name"] = flow.Name,
                ["type"] = flow.FlowType,
                ["roles"] = ToArray(flow.RoleRefs),
            });
        }

        var dictionaries = new JsonObject();
        foreach (var dictionary in ontology.DataDictionaries.Values)
        {
            foreach (var type in dictionary.Types)
            {
                var items = new JsonArray();
                foreach (var item in type.Items.Where(i => i.Enabled))
                {
                    items.Add(new JsonObject { ["code"] = item.Code, ["label"] = item.Label });
                }

                dictionaries[type.TypeCode] = items;
            }
        }

        var tables = new JsonArray();
        foreach (var table in ontology.ReadableTables.Values)
        {
            var columns = new JsonArray();
            foreach (var column in table.Columns)
            {
                columns.Add(new JsonObject
                {
                    ["name"] = column.Name,
                    ["label"] = column.Label,
                    ["type"] = column.Type,
                });
            }

            tables.Add(new JsonObject
            {
                ["table"] = table.Table,
                ["alias"] = table.Alias,
                ["columns"] = columns,
            });
        }

        return Task.FromResult(Ok(new JsonObject
        {
            ["domain"] = ontology.Domain,
            ["application"] = ontology.ApplicationName,
            ["aggregates"] = aggregates,
            ["behaviors"] = behaviors,
            ["rules"] = rules,
            ["flows"] = flows,
            ["data_dictionaries"] = dictionaries,
            ["readable_tables"] = tables,
        }));
    }

    [McpServerTool(Name = "invoke_capability")]
    [Description("执行一个业务能力（先调 list_capabilities 拿 id 与入参）。写行为默认不可用；返回渲染协议（text/table/chart/action）。")]
    public async Task<string> InvokeCapability(
        [Description("能力 id，如 customer.list / workbench.todo")] string capability,
        [Description("入参 JSON 字符串，如 {\"page\":1,\"size\":10}；无入参可留空")] string? argumentsJson,
        CancellationToken cancellationToken)
    {
        try
        {
            var target = session.Capabilities.Find(capability);
            if (target is null)
            {
                return Fail(new BusinessException($"能力「{capability}」不存在。"));
            }

            var arguments = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JsonObject()
                : JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject();

            var result = await session.RunAsync(
                async call =>
                {
                    var user = call.User;
                    if (!optionsAccessor.AllowWriteBehaviors && target.IsWrite)
                    {
                        throw new BusinessException(
                            "当前 MCP 只读：写行为未开放。请通过固定业务页面执行，或在配置中开启 Mcp:AllowWriteBehaviors。");
                    }

                    if (!string.IsNullOrEmpty(target.PermissionCode) && !user.Has(target.PermissionCode))
                    {
                        throw new BusinessException("无权限执行该操作", ErrorCodes.Forbidden);
                    }

                    var context = session.CreateContext(call, cancellationToken);
                    var capabilityResult = await target.Invoke(arguments, context).ConfigureAwait(false);
                    await AuditService.WriteAsync(
                        call.Data,
                        user.UserId,
                        user.Username,
                        "MCP_TOOL_CALL",
                        $"{target.Id} {arguments.ToJsonString()}",
                        cancellationToken).ConfigureAwait(false);
                    return capabilityResult;
                },
                cancellationToken).ConfigureAwait(false);

            return Ok(new JsonObject
            {
                ["capability"] = target.Id,
                ["type"] = result.Type,
                ["summary"] = result.Summary,
                ["payload"] = result.Payload.DeepClone(),
            });
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "readonly_sql_query")]
    [Description("执行只读 SQL（仅 SELECT / WITH ... SELECT、仅白名单表、强制 LIMIT、超时保护）。统计/聚合/自定义列查询用它。chart_type: none | bar | line | pie。")]
    public async Task<string> ReadOnlySqlQuery(
        [Description("只读 SELECT 语句")] string sql,
        [Description("图表类型：none（表格）/ bar / line / pie")] string? chartType,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await session.RunAsync(
                async call =>
                {
                    // 只读 SQL 本身仍走 Npgsql 租户连接（唯一例外，连接懒开）；
                    // 但审计是业务写，统一走 SDK RPC，不再借 Npgsql 写。
                    var db = await call.OpenDbAsync(cancellationToken).ConfigureAwait(false);
                    var rows = await sqlExecutor.ExecuteAsync(db, sql, cancellationToken).ConfigureAwait(false);
                    await AuditService.WriteAsync(
                        call.Data,
                        call.User.UserId,
                        call.User.Username,
                        "MCP_READONLY_SQL",
                        sql,
                        cancellationToken).ConfigureAwait(false);

                    var normalizedChart = (chartType ?? "none").ToLowerInvariant();
                    return normalizedChart is "bar" or "line" or "pie"
                        ? RenderHelper.Chart(normalizedChart, "查询结果", rows, session.Ontology)
                        : RenderHelper.Table(rows, session.Ontology);
                },
                cancellationToken).ConfigureAwait(false);

            return Ok(new JsonObject
            {
                ["type"] = result.Type,
                ["summary"] = result.Summary,
                ["payload"] = result.Payload.DeepClone(),
            });
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "list_tenants")]
    [Description("列出当前服务身份所属的租户（Keycloak Organization → 账套）。")]
    public async Task<string> ListTenants(CancellationToken cancellationToken)
    {
        try
        {
            var (identity, _) = await session.ResolveAsync(cancellationToken).ConfigureAwait(false);
            var tenants = await session.RunAsync(
                // 跨租户读必须走 SECURITY DEFINER 的 my_tenants()：租户会话里直接查 tenants 只会返回当前账套一行
                async call => await call.Data
                    .CallAsync<MyTenantRow>("my_tenants", null, cancellationToken)
                    .ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            var rows = new JsonArray();
            foreach (var tenant in tenants)
            {
                rows.Add(new JsonObject
                {
                    ["id"] = tenant.Id.ToString(),
                    ["code"] = tenant.Code,
                    ["name"] = tenant.Name,
                    ["keycloak_org_alias"] = tenant.KeycloakOrgAlias,
                    ["app_role"] = tenant.AppRole,
                });
            }

            return Ok(new JsonObject
            {
                ["subject"] = identity.Subject,
                ["current_tenant"] = identity.TenantAlias,
                ["tenants"] = rows,
            });
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    private static JsonArray ToAttributes(IReadOnlyList<OntologyAttribute> attributes)
    {
        var array = new JsonArray();
        foreach (var attribute in attributes)
        {
            array.Add(new JsonObject
            {
                ["name"] = attribute.Name,
                ["column"] = attribute.ColumnName,
                ["label"] = attribute.Label,
                ["type"] = attribute.Type,
                ["required"] = attribute.Required,
            });
        }

        return array;
    }

    private static JsonArray ToArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return array;
    }

    private static string Ok(JsonNode payload)
        => new JsonObject
        {
            ["ok"] = true,
            ["data"] = payload,
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    private static string Fail(Exception exception)
        => new JsonObject
        {
            ["ok"] = false,
            ["error"] = exception.Message,
            ["error_type"] = exception.GetType().Name,
        }.ToJsonString();
}

/// <summary>MCP 只读/写行为开关的薄封装（避免工具类直接依赖 IOptions）。</summary>
public sealed class McpOptionsAccessor(Microsoft.Extensions.Options.IOptions<McpOptions> options)
{
    public bool AllowWriteBehaviors => options.Value.AllowWriteBehaviors;
}
