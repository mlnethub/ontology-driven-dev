using System.Text.Json.Nodes;

namespace TechBase.Core.Ontology;

public sealed record OntologyAttribute(
    string Name,
    string Label,
    string Type,
    bool Required,
    string? DictionaryId,
    string? DictionaryTypeCode,
    IReadOnlyList<string> EnumValues,
    string? DefaultValue)
{
    /// <summary>物理列名（下划线）。</summary>
    public string ColumnName => Name.ToSnakeCase();
}

public sealed record OntologyEntity(string Alias, string? TableName, IReadOnlyList<OntologyAttribute> Attributes)
{
    public string Table => string.IsNullOrWhiteSpace(TableName) ? Alias.ToSnakeCase() : TableName;
}

public sealed record OntologyAggregate(
    string Id,
    string Name,
    string Alias,
    string? TableName,
    string? Description,
    IReadOnlyList<string> Lifecycle,
    IReadOnlyList<OntologyAttribute> Attributes,
    IReadOnlyList<OntologyEntity> Entities)
{
    public string Table => string.IsNullOrWhiteSpace(TableName) ? Alias.ToSnakeCase() : TableName;
}

public sealed record DictItem(string Code, string Label, bool Enabled, int SortOrder);

public sealed record DictionaryType(string TypeCode, string TypeName, IReadOnlyList<DictItem> Items);

public sealed record DataDictionary(string Id, string Name, IReadOnlyList<DictionaryType> Types);

public sealed record SyncTrigger(string? RuleRef, string? BehaviorRef, string? FlowRef, string? Description);

public sealed record OntologyBehavior(
    string Id,
    string Name,
    string BehaviorType,
    string? TargetAggregate,
    string? Description,
    IReadOnlyList<SyncTrigger> SyncTriggers);

public sealed record RuleInputParam(string Name, string Type, string? SourceField);

public sealed record OntologyRule(
    string Id,
    string Name,
    string? RuleType,
    string? Description,
    string Expression,
    IReadOnlyList<RuleInputParam> InputParams);

public sealed record ActorRole(string RoleId, string Name, IReadOnlyList<string> Permissions);

public sealed record ActorPermission(string PermissionId, string TargetType, string TargetRef, string DataScope);

public sealed record OntologyFlow(
    string Id,
    string Name,
    string FlowType,
    string? Description,
    IReadOnlyList<string> RoleRefs,
    string? TriggerBehavior,
    string? StartActivity,
    IReadOnlyList<string> EndActivities,
    JsonNode? NodeGraph);

public sealed record QueryReport(string Id, string Name, string? ReportType, string? BehaviorRef, string? Description);

public sealed record ScreenElement(string Id, string Type, string Label, bool Required, string? DataBinding);

public sealed record ScreenAction(string ActionId, string Name, string ActionType, string? BehaviorRef);

public sealed record Screen(
    string ScreenId,
    string Name,
    string ScreenType,
    IReadOnlyList<ScreenElement> Elements,
    IReadOnlyList<ScreenAction> Actions);

public sealed record MenuNode(string MenuId, string Name, string? ScreenRef, IReadOnlyList<MenuNode> Children);

public sealed record DbColumn(string Name, string Label, string Type);

public sealed record DbTable(string Table, string Alias, IReadOnlyList<DbColumn> Columns);
