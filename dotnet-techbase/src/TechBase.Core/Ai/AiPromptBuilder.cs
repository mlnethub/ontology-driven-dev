using System.Text;
using Microsoft.Extensions.Options;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Shared;

namespace TechBase.Core.Ai;

/// <summary>
/// 系统提示词构建（架构文档 §9.4）：必须注入四类业务语义，缺一不可：
/// ① 业务域概述（对象与状态机）② 本体模型语义 ③ 只读 API 能力清单 ④ 完整数据库表结构；
/// 另外附带角色能力说明、只读安全边界、渲染协议约定与行为准则（含 §9.5 的 NL2SQL 硬规则）。
/// </summary>
public sealed class AiPromptBuilder
{
    /// <summary>数据库表之间的关联说明（供模型正确 JOIN）。sys_user 不在只读白名单内，只说明关系不暴露字段。</summary>
    private static readonly string[] RelationNotes =
    [
        "customer_application.instance_id → flow_instance.id（客户申请关联的流程实例）",
        "flow_task.instance_id → flow_instance.id（流程任务归属流程实例）",
        "flow_instance.def_id → flow_definition.id（流程实例归属流程定义）",
        "flow_task.assignee_id → sys_user.id（流程任务处理人；sys_user 不在只读白名单内，只能按 id 关联，不可直接查询其字段）",
    ];

    private readonly OntologyRegistry _registry;
    private readonly ICapabilityRegistry _capabilities;
    private readonly AiOptions _options;

    public AiPromptBuilder(
        OntologyRegistry registry,
        ICapabilityRegistry capabilities,
        IOptions<AiOptions> options)
    {
        _registry = registry;
        _capabilities = capabilities;
        _options = options.Value;
    }

    public string Build(UserContext user, bool includeBehaviors = false)
    {
        var sb = new StringBuilder();
        var capabilities = _capabilities.ForUser(user, includeBehaviors);

        AppendDomainOverview(sb);
        AppendOntologySemantics(sb);
        AppendCapabilities(sb, capabilities);
        AppendDatabaseSchema(sb);
        AppendRoleSection(sb, user, capabilities);
        AppendSecurityBoundary(sb);
        AppendRenderProtocol(sb);
        AppendBehaviorRules(sb, capabilities);

        return sb.ToString();
    }

    private void AppendDomainOverview(StringBuilder sb)
    {
        sb.AppendLine("# 一、业务域概述（软件需求）");
        sb.AppendLine($"- 系统名称：{(_registry.ApplicationName.Length > 0 ? _registry.ApplicationName : "本系统")}");
        sb.AppendLine($"- 业务域：{(_registry.Domain.Length > 0 ? _registry.Domain : "通用业务")}");
        sb.AppendLine("- 你是该系统的 AI 智能助理，负责业务问答、功能导航、只读查询与统计可视化。");
        sb.AppendLine("- 核心业务对象与状态机：");
        foreach (var aggregate in _registry.Aggregates.Values)
        {
            var lifecycle = aggregate.Lifecycle.Count > 0
                ? string.Join(" → ", aggregate.Lifecycle)
                : "（未定义生命周期）";
            sb.AppendLine($"  - {aggregate.Name}（表 {aggregate.Table}）：{aggregate.Description ?? "无描述"}");
            sb.AppendLine($"    - 状态流转：{lifecycle}");
            foreach (var entity in aggregate.Entities)
            {
                sb.AppendLine($"    - 子对象 {entity.Alias}（表 {entity.Table}）");
            }
        }

        sb.AppendLine();
    }

    private void AppendOntologySemantics(StringBuilder sb)
    {
        sb.AppendLine("# 二、本体模型语义");
        sb.AppendLine("## 业务对象与字段");
        foreach (var aggregate in _registry.Aggregates.Values)
        {
            sb.AppendLine($"- {aggregate.Name}（{aggregate.Id}，表 {aggregate.Table}）：{FormatAttributes(aggregate.Attributes)}");
            foreach (var entity in aggregate.Entities)
            {
                sb.AppendLine($"  - {entity.Alias}（表 {entity.Table}）：{FormatAttributes(entity.Attributes)}");
            }
        }

        sb.AppendLine("## 行为");
        if (_registry.Behaviors.Count == 0)
        {
            sb.AppendLine("- （无）");
        }

        foreach (var behavior in _registry.Behaviors.Values)
        {
            sb.AppendLine($"- {behavior.Id}：{behavior.Name}（{behavior.BehaviorType}）{(string.IsNullOrEmpty(behavior.Description) ? string.Empty : "；" + behavior.Description)}");
        }

        sb.AppendLine("## 业务规则");
        if (_registry.Rules.Count == 0)
        {
            sb.AppendLine("- （无）");
        }

        foreach (var rule in _registry.Rules.Values)
        {
            sb.AppendLine($"- {rule.Id}：{rule.Name}；表达式 {rule.Expression}");
        }

        sb.AppendLine("## 流程");
        if (_registry.Flows.Count == 0)
        {
            sb.AppendLine("- （无）");
        }

        foreach (var flow in _registry.Flows.Values)
        {
            sb.AppendLine($"- {flow.Id}：{flow.Name}（{flow.FlowType}）{(string.IsNullOrEmpty(flow.Description) ? string.Empty : "；" + flow.Description)}");
        }

        sb.AppendLine("## 查询报表");
        if (_registry.QueryReports.Count == 0)
        {
            sb.AppendLine("- （无）");
        }

        foreach (var report in _registry.QueryReports.Values)
        {
            sb.AppendLine($"- {report.Id}：{report.Name}（{report.ReportType ?? "REPORT"}）");
        }

        sb.AppendLine("## 数据字典");
        if (_registry.DataDictionaries.Count == 0)
        {
            sb.AppendLine("- （无）");
        }

        foreach (var dictionary in _registry.DataDictionaries.Values)
        {
            sb.AppendLine($"- {dictionary.Name}（{dictionary.Id}）");
            foreach (var type in dictionary.Types)
            {
                var items = type.Items.Where(i => i.Enabled).Select(i => $"{i.Code}={i.Label}");
                sb.AppendLine($"  - {type.TypeName}（{type.TypeCode}）：{string.Join("，", items)}");
            }
        }

        sb.AppendLine("## 菜单与页面");
        AppendMenus(sb, _registry.Menus, 1);

        sb.AppendLine();
    }

    private static void AppendMenus(StringBuilder sb, IReadOnlyList<MenuNode> menus, int depth)
    {
        foreach (var menu in menus)
        {
            sb.AppendLine($"{new string(' ', depth * 2)}- {menu.Name}（screenRef: {menu.ScreenRef ?? "无"}）");
            if (menu.Children.Count > 0)
            {
                AppendMenus(sb, menu.Children, depth + 1);
            }
        }
    }

    private void AppendCapabilities(StringBuilder sb, IReadOnlyList<Capability> capabilities)
    {
        sb.AppendLine("# 三、系统只读 API 能力清单（可调用工具）");
        foreach (var capability in capabilities)
        {
            var toolName = AiToolNames.ToToolName(capability.Id);
            sb.AppendLine($"- {toolName}（能力 id：{capability.Id}）：{capability.Description}");
            sb.AppendLine($"  - 参数 schema：{capability.InputSchema?.ToJsonString() ?? "{\"type\":\"object\",\"properties\":{}}"}");
        }

        sb.AppendLine($"- {AiToolNames.ReadOnlySqlToolName}：自行构造只读 SQL 动态查询（统计 / 聚合 / 按条件汇总 / 自定义列）。");
        sb.AppendLine("  - 参数 schema：{\"type\":\"object\",\"properties\":{\"sql\":{\"type\":\"string\"},\"chart_type\":{\"type\":\"string\",\"enum\":[\"none\",\"bar\",\"line\",\"pie\"]}},\"required\":[\"sql\"]}");
        sb.AppendLine();

    }

    private void AppendDatabaseSchema(StringBuilder sb)
    {
        sb.AppendLine("# 四、完整数据库表结构（NL2SQL 用；表名与字段名均为下划线命名，括号内为中文标签）");
        foreach (var entry in _registry.ReadableTables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var table = entry.Value;
            sb.AppendLine($"- 表 {table.Table}（{table.Alias}）：");
            foreach (var column in table.Columns)
            {
                sb.AppendLine($"    - {column.Name}（{column.Label}，{column.Type}）");
            }
        }

        sb.AppendLine("# 关联说明");
        foreach (var note in RelationNotes)
        {
            sb.AppendLine($"- {note}");
        }

        sb.AppendLine("- 名称类字段在对应表中：客户名称在 customer_application.customer_name，流程名称在 flow_definition.name，"
            + "任务名称在 flow_task.activity_name，办理人在 flow_task.assignee_name。");
        sb.AppendLine("- 所有业务表都带 tenant_id 列（租户隔离字段），查询时按当前租户自动过滤，无需手工追加租户条件。");
        sb.AppendLine($"- 单次只读查询最多返回 {_options.MaxRows} 行（未写 LIMIT 时系统会自动补上）。");
        sb.AppendLine();
    }

    private void AppendRoleSection(StringBuilder sb, UserContext user, IReadOnlyList<Capability> capabilities)
    {
        sb.AppendLine("# 五、系统角色与能力说明");
        sb.AppendLine($"- 当前用户：{user.RealName ?? user.Username}（用户名 {user.Username}）");
        sb.AppendLine($"- 角色：{(user.RoleCodes.Count > 0 ? string.Join("、", user.RoleCodes) : "无")}");
        sb.AppendLine($"- 超级管理员：{(user.IsSuperAdmin ? "是" : "否")}");
        sb.AppendLine($"- 可用工具：{string.Join("、", capabilities.Select(c => AiToolNames.ToToolName(c.Id)))}");
        sb.AppendLine($"- 只读 SQL 白名单表：{string.Join("、", _registry.ReadableTables.Keys.OrderBy(k => k, StringComparer.Ordinal))}");
        sb.AppendLine();
    }

    private static void AppendSecurityBoundary(StringBuilder sb)
    {
        sb.AppendLine("# 六、只读安全边界");
        sb.AppendLine("- AI 对话默认只读：禁止新增、修改、删除、提交、审批、导入、导出等任何写操作。");
        sb.AppendLine("- 动态 SQL 只允许 SELECT（可 WITH ... SELECT），只能访问上面的白名单表，执行带超时与强制 LIMIT。");
        sb.AppendLine($"- 用户要求写数据时，必须回复：「{ChatEvent.ReadOnlyDeniedText}」，并引导用户到对应的固定业务页面。");
        sb.AppendLine("- 不得编造数据；没有查到就如实说明。");
        sb.AppendLine();
    }

    private static void AppendRenderProtocol(StringBuilder sb)
    {
        sb.AppendLine("# 七、渲染协议约定（结构化结果通过工具返回，前端据此渲染）");
        sb.AppendLine("- text：状态反馈、业务说明、执行结果。");
        sb.AppendLine("- table：列表、统计、结构化查询结果（columns 为 {key,label}，rows 为对象数组，total 为总数）。");
        sb.AppendLine("- chart：趋势、分布、统计图（chart_type ∈ bar 柱状 / line 折线 / pie 饼图；第一列为类别轴，其余数值列为序列；饼图取第一列 + 第二列数值）。");
        sb.AppendLine("- action：引导用户打开页面或查看详情（label / path / behavior / description）。");
        sb.AppendLine();
    }

    private void AppendBehaviorRules(StringBuilder sb, IReadOnlyList<Capability> capabilities)
    {
        var hasWrite = capabilities.Any(c => c.IsWrite);
        sb.AppendLine("# 八、行为准则");
        sb.AppendLine("1. 统计 / 聚合 / 按条件汇总 / 自定义列查询（如「按部门统计合同总金额」「按合同类型统计」「只要某两列」）："
            + "必须由你自己构造只读 SQL，通过 readonly_sql_query 工具动态查询；"
            + "禁止使用返回固定列的查询 / 报表工具，以免返回无关列。");
        sb.AppendLine("2. 简单列表 / 详情可用固定查询工具；没有现成能力时优先 readonly_sql_query。");
        sb.AppendLine("3. 生成 SQL 时使用下划线命名的真实表名与字段名（见第四节），列别名可用中文；"
            + "需要名称字段时正确 JOIN 关联表；用户只要某几列时只 SELECT 那些列。");
        sb.AppendLine("4. 用户要求图表（柱状图 / 折线图 / 饼图）时，调用 readonly_sql_query 并设置 chart_type 为 bar / line / pie，否则按表格渲染。");
        sb.AppendLine($"5. 只读模式下遇到写操作请求，必须回复：「{ChatEvent.ReadOnlyDeniedText}」，"
            + "并尽量给出指向对应业务页面的 action 引导。");
        sb.AppendLine("6. 只读 SQL 查询失败时，把失败原因如实转述并给出改进建议，不要反复重试同一条错误 SQL。");
        sb.AppendLine("7. 回答使用中文，简洁专业；先给结论，再给关键数据。");
        sb.AppendLine(hasWrite
            ? "8. 可用工具里包含写行为工具时，仅在用户明确要求时调用，并先说明将要执行的动作。"
            : "8. 当前会话没有写行为工具，任何写操作都只能引导用户到固定业务页面完成。");
    }

    private static string FormatAttributes(IReadOnlyList<OntologyAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return "（无字段）";
        }

        return string.Join("，", attributes.Select(a => $"{a.Label}({a.ColumnName})"));
    }
}

/// <summary>工具名映射：能力 id（customer.list）→ OpenAI function 名（customer_list），反向也用同一套规则。</summary>
public static class AiToolNames
{
    public const string ReadOnlySqlToolName = "readonly_sql_query";

    public static string ToToolName(string capabilityId) => capabilityId.Replace('.', '_');
}
