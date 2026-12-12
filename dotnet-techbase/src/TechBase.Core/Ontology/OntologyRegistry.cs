using System.Text.Json;
using System.Text.Json.Nodes;

namespace TechBase.Core.Ontology;

/// <summary>
/// 运行时语义注册表（架构文档第 7 章）：启动时解析 manifest.json 指向的七模型 YAML，
/// 构建内存语义索引，供 API 层、能力层、AI 编排层、前端元数据与只读 SQL 白名单共用。
/// </summary>
public sealed class OntologyRegistry
{
    public string Domain { get; init; } = string.Empty;

    public string ApplicationName { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, OntologyAggregate> Aggregates { get; init; } =
        new Dictionary<string, OntologyAggregate>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, OntologyEntity> Entities { get; init; } =
        new Dictionary<string, OntologyEntity>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, DataDictionary> DataDictionaries { get; init; } =
        new Dictionary<string, DataDictionary>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, OntologyBehavior> Behaviors { get; init; } =
        new Dictionary<string, OntologyBehavior>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, OntologyRule> Rules { get; init; } =
        new Dictionary<string, OntologyRule>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ActorRole> Roles { get; init; } =
        new Dictionary<string, ActorRole>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ActorPermission> Permissions { get; init; } =
        new Dictionary<string, ActorPermission>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, OntologyFlow> Flows { get; init; } =
        new Dictionary<string, OntologyFlow>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, QueryReport> QueryReports { get; init; } =
        new Dictionary<string, QueryReport>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Screen> Screens { get; init; } =
        new Dictionary<string, Screen>(StringComparer.Ordinal);

    public IReadOnlyList<MenuNode> Menus { get; init; } = [];

    /// <summary>M1 推导出的业务表（只读 SQL 白名单来源之一）。</summary>
    public IReadOnlyDictionary<string, DbTable> BusinessTables { get; init; } =
        new Dictionary<string, DbTable>(StringComparer.OrdinalIgnoreCase);

    /// <summary>系统表（流程引擎与审计），只读 SQL 白名单来源之二。</summary>
    public IReadOnlyDictionary<string, DbTable> SystemTables { get; init; } = BuildSystemTables();

    /// <summary>AI 只读 SQL 可访问的全部表。</summary>
    public IReadOnlyDictionary<string, DbTable> ReadableTables
    {
        get
        {
            var merged = new Dictionary<string, DbTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in BusinessTables)
            {
                merged[table.Key] = table.Value;
            }

            foreach (var table in SystemTables)
            {
                merged[table.Key] = table.Value;
            }

            return merged;
        }
    }

    public bool IsReadableTable(string table) => ReadableTables.ContainsKey(table);

    public IReadOnlyList<DictItem> GetDictionaryItems(string dictionaryId, string? typeCode = null)
    {
        if (!DataDictionaries.TryGetValue(dictionaryId, out var dictionary))
        {
            return [];
        }

        var type = typeCode is null
            ? dictionary.Types.FirstOrDefault()
            : dictionary.Types.FirstOrDefault(t => string.Equals(t.TypeCode, typeCode, StringComparison.OrdinalIgnoreCase));

        return type?.Items.Where(item => item.Enabled).ToList() ?? [];
    }

    public static OntologyRegistry Load(string modelsDir)
    {
        var aggregates = new Dictionary<string, OntologyAggregate>(StringComparer.Ordinal);
        var entities = new Dictionary<string, OntologyEntity>(StringComparer.Ordinal);
        var dictionaries = new Dictionary<string, DataDictionary>(StringComparer.Ordinal);
        var behaviors = new Dictionary<string, OntologyBehavior>(StringComparer.Ordinal);
        var rules = new Dictionary<string, OntologyRule>(StringComparer.Ordinal);
        var roles = new Dictionary<string, ActorRole>(StringComparer.Ordinal);
        var permissions = new Dictionary<string, ActorPermission>(StringComparer.Ordinal);
        var flows = new Dictionary<string, OntologyFlow>(StringComparer.Ordinal);
        var reports = new Dictionary<string, QueryReport>(StringComparer.Ordinal);
        var screens = new Dictionary<string, Screen>(StringComparer.Ordinal);
        var menus = new List<MenuNode>();
        var tables = new Dictionary<string, DbTable>(StringComparer.OrdinalIgnoreCase);
        var domain = string.Empty;
        var applicationName = string.Empty;

        foreach (var file in ResolveModelFiles(modelsDir))
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var data = Yaml.LoadFile(file);
            domain = data.Str("domain") ?? domain;

            switch (data.Str("model_type"))
            {
                case "OBJECT":
                    RegisterObjectModel(data, aggregates, entities, dictionaries, tables);
                    break;
                case "BEHAVIOR":
                    foreach (var item in data.Children("behaviors"))
                    {
                        var behavior = new OntologyBehavior(
                            item.Str("id", string.Empty),
                            item.Str("name", string.Empty),
                            item.Str("behaviorType", "COMMAND"),
                            item.Str("targetAggregate"),
                            item.Str("description"),
                            item.Children("syncTriggers")
                                .Select(t => new SyncTrigger(
                                    t.Str("ruleRef"),
                                    t.Str("behaviorRef"),
                                    t.Str("flowRef"),
                                    t.Str("description")))
                                .ToList());
                        behaviors[behavior.Id] = behavior;
                    }

                    break;
                case "RULE":
                    foreach (var item in data.Children("rules"))
                    {
                        var rule = new OntologyRule(
                            item.Str("id", string.Empty),
                            item.Str("name", string.Empty),
                            item.Str("ruleType"),
                            item.Str("description"),
                            item.Str("expression", "true"),
                            item.Children("inputParams")
                                .Select(p => new RuleInputParam(
                                    p.Str("name", string.Empty),
                                    p.Str("type", "String"),
                                    p.Str("sourceField")))
                                .ToList());
                        rules[rule.Id] = rule;
                    }

                    break;
                case "ACTOR":
                    foreach (var item in data.Children("roles"))
                    {
                        var role = new ActorRole(
                            item.Str("roleId", string.Empty),
                            item.Str("name", string.Empty),
                            item.Strings("permissions"));
                        roles[role.RoleId] = role;
                    }

                    foreach (var item in data.Children("permissions"))
                    {
                        var permission = new ActorPermission(
                            item.Str("permissionId", string.Empty),
                            item.Str("targetType", "BEHAVIOR"),
                            item.Str("targetRef", string.Empty),
                            item.Str("dataScope", "ALL"));
                        permissions[permission.PermissionId] = permission;
                    }

                    break;
                case "FLOW":
                    foreach (var item in data.Children("flows"))
                    {
                        var trigger = item.Child("trigger");
                        var flow = new OntologyFlow(
                            item.Str("id", string.Empty),
                            item.Str("name", string.Empty),
                            item.Str("flowType", "APPROVAL"),
                            item.Str("description"),
                            item.Strings("roleRefs"),
                            trigger.Str("behaviorRef"),
                            item.Str("startActivity"),
                            item.Strings("endActivities"),
                            JsonSerializer.SerializeToNode(item.Get("nodeGraph")));
                        flows[flow.Id] = flow;
                    }

                    break;
                case "REPORT":
                    foreach (var item in data.Children("query_reports"))
                    {
                        var report = new QueryReport(
                            item.Str("id", string.Empty),
                            item.Str("name", string.Empty),
                            item.Str("reportType"),
                            item.Str("behaviorRef"),
                            item.Str("description"));
                        reports[report.Id] = report;
                    }

                    break;
                case "UI":
                    var application = data.Child("application");
                    applicationName = application.Str("name") ?? applicationName;
                    menus = application.Children("menus").Select(ParseMenu).ToList();
                    foreach (var item in data.Children("screens"))
                    {
                        var screen = new Screen(
                            item.Str("screenId", string.Empty),
                            item.Str("name", string.Empty),
                            item.Str("screenType", "SINGLE_FORM"),
                            item.Children("elements")
                                .Select(e => new ScreenElement(
                                    e.Str("id", string.Empty),
                                    e.Str("type", "TEXTBOX"),
                                    e.Str("label", string.Empty),
                                    e.Bool("required"),
                                    e.Str("dataBinding")))
                                .ToList(),
                            item.Children("actions")
                                .Select(a => new ScreenAction(
                                    a.Str("actionId", string.Empty),
                                    a.Str("name", string.Empty),
                                    a.Str("actionType", "BUTTON"),
                                    a.Str("behaviorRef")))
                                .ToList());
                        screens[screen.ScreenId] = screen;
                    }

                    break;
            }
        }

        return new OntologyRegistry
        {
            Domain = domain,
            ApplicationName = applicationName,
            Aggregates = aggregates,
            Entities = entities,
            DataDictionaries = dictionaries,
            Behaviors = behaviors,
            Rules = rules,
            Roles = roles,
            Permissions = permissions,
            Flows = flows,
            QueryReports = reports,
            Screens = screens,
            Menus = menus,
            BusinessTables = tables,
        };
    }

    private static IReadOnlyList<string> ResolveModelFiles(string modelsDir)
    {
        var manifestPath = Path.Combine(modelsDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            // 没有 manifest 时退回按文件名加载，保证底座可裸跑
            return Directory.Exists(modelsDir)
                ? Directory.GetFiles(modelsDir, "*.yaml").OrderBy(f => f, StringComparer.Ordinal).ToList()
                : [];
        }

        using var stream = File.OpenRead(manifestPath);
        using var document = JsonDocument.Parse(stream);
        if (!document.RootElement.TryGetProperty("model_files", out var files)
            || files.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return files.EnumerateArray()
            .Select(element => Path.Combine(modelsDir, element.GetString() ?? string.Empty))
            .Where(File.Exists)
            .ToList();
    }

    private static void RegisterObjectModel(
        IDictionary<string, object?> data,
        IDictionary<string, OntologyAggregate> aggregates,
        IDictionary<string, OntologyEntity> entities,
        IDictionary<string, DataDictionary> dictionaries,
        IDictionary<string, DbTable> tables)
    {
        foreach (var item in data.Children("aggregates"))
        {
            var attributes = item.Children("attributes").Select(ParseAttribute).ToList();
            var childEntities = item.Children("entities")
                .Select(e => new OntologyEntity(
                    e.Str("alias", string.Empty),
                    e.Str("tableName"),
                    e.Children("attributes").Select(ParseAttribute).ToList()))
                .ToList();

            var aggregate = new OntologyAggregate(
                item.Str("id", string.Empty),
                item.Str("name", string.Empty),
                item.Str("alias", string.Empty),
                item.Str("tableName"),
                item.Str("description"),
                item.Strings("lifecycle"),
                attributes,
                childEntities);

            aggregates[aggregate.Id] = aggregate;
            tables[aggregate.Table] = ToDbTable(aggregate.Table, aggregate.Alias, attributes);

            foreach (var entity in childEntities)
            {
                entities[entity.Alias] = entity;
                tables[entity.Table] = ToDbTable(entity.Table, entity.Alias, entity.Attributes);
            }
        }

        foreach (var item in data.Children("data_dictionaries"))
        {
            var dictionary = new DataDictionary(
                item.Str("id", string.Empty),
                item.Str("name", string.Empty),
                item.Children("types")
                    .Select(t => new DictionaryType(
                        t.Str("typeCode", string.Empty),
                        t.Str("typeName", string.Empty),
                        t.Children("items")
                            .Select(i => new DictItem(
                                i.Str("code", string.Empty),
                                i.Str("label", string.Empty),
                                i.Bool("enabled", true),
                                i.Int("sortOrder")))
                            .ToList()))
                    .ToList());
            dictionaries[dictionary.Id] = dictionary;
        }
    }

    private static OntologyAttribute ParseAttribute(IDictionary<string, object?> item)
    {
        var dictionaryRef = item.Child("dictionaryRef");
        return new OntologyAttribute(
            item.Str("name", string.Empty),
            item.Str("label", item.Str("name", string.Empty)),
            item.Str("type", "String"),
            item.Bool("required"),
            dictionaryRef.Str("dictionaryId"),
            dictionaryRef.Str("typeCode"),
            item.Strings("enumValues"),
            item.Str("defaultValue"));
    }

    private static MenuNode ParseMenu(IDictionary<string, object?> item) => new(
        item.Str("menuId", string.Empty),
        item.Str("name", string.Empty),
        item.Str("screenRef"),
        item.Children("children").Select(ParseMenu).ToList());

    private static DbTable ToDbTable(string table, string alias, IReadOnlyList<OntologyAttribute> attributes)
        => new(
            table,
            alias,
            attributes
                .Select(a => new DbColumn(a.ColumnName, a.Label, a.Type))
                .ToList());

    private static IReadOnlyDictionary<string, DbTable> BuildSystemTables()
    {
        DbColumn C(string name, string label, string type = "String") => new(name, label, type);

        var tables = new[]
        {
            new DbTable("flow_definition", "流程定义", [
                C("id", "主键", "Long"), C("code", "流程编码"), C("name", "流程名称"),
                C("flow_type", "流程类型"), C("trigger_type", "触发方式"), C("trigger_behavior", "触发行为"),
                C("version", "版本", "Int"), C("status", "状态(0草稿/1已发布)", "Int"),
                C("created_at", "创建时间", "DateTime"),
            ]),
            new DbTable("flow_instance", "流程实例", [
                C("id", "主键", "Long"), C("def_id", "流程定义ID", "Long"), C("business_key", "业务键"),
                C("status", "状态(RUNNING/APPROVED/REJECTED/TERMINATED)"), C("creator_id", "发起人ID", "Long"),
                C("started_at", "开始时间", "DateTime"), C("ended_at", "结束时间", "DateTime"),
            ]),
            new DbTable("flow_task", "流程任务", [
                C("id", "主键", "Long"), C("instance_id", "实例ID", "Long"), C("activity_id", "活动ID"),
                C("activity_type", "活动类型"), C("activity_name", "活动名称"), C("role_ref", "审批角色"),
                C("assignee_id", "处理人ID", "Long"), C("assignee_name", "处理人"),
                C("status", "状态(TODO/DONE/CANCEL)"), C("action", "动作(APPROVE/REJECT/RETURN)"),
                C("created_at", "创建时间", "DateTime"), C("done_at", "完成时间", "DateTime"),
            ]),
            new DbTable("flow_history", "流程历史", [
                C("id", "主键", "Long"), C("instance_id", "实例ID", "Long"), C("activity_id", "活动ID"),
                C("activity_name", "活动名称"), C("operator_id", "操作人ID", "Long"),
                C("operator_name", "操作人"), C("action", "动作"), C("comment", "意见"),
                C("created_at", "时间", "DateTime"),
            ]),
            new DbTable("audit_logs", "审计日志", [
                C("id", "主键", "Long"), C("user_id", "用户ID", "Long"), C("username", "用户名"),
                C("action", "动作"), C("detail", "明细"), C("created_at", "时间", "DateTime"),
            ]),
        };

        return tables.ToDictionary(t => t.Table, t => t, StringComparer.OrdinalIgnoreCase);
    }
}
