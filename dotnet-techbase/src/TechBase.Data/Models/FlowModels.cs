using System.Text.Json;
using System.Text.Json.Serialization;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

/// <summary>流程定义 / 实例 / 任务 / 历史。jsonb 列用 JsonElement 原样承接，由业务层解析。</summary>
[Table("flow_definition")]
public sealed class FlowDefinitionRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("code")] public string Code { get; set; } = string.Empty;

    [Column("name")] public string Name { get; set; } = string.Empty;

    [Column("flow_type")] public string FlowType { get; set; } = string.Empty;

    [Column("trigger_type")] public string TriggerType { get; set; } = "MANUAL";

    [Column("trigger_behavior")] public string? TriggerBehavior { get; set; }

    [Column("description")] public string? Description { get; set; }

    [Column("node_graph")] public JsonElement NodeGraph { get; set; } = JsonDefaults.Null;

    [Column("version")] public int Version { get; set; }

    [Column("status")] public short Status { get; set; }

    [Column("created_by")] public long? CreatedBy { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("flow_instance")]
public sealed class FlowInstanceRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("def_id")] public long DefId { get; set; }

    [Column("business_key")] public string BusinessKey { get; set; } = string.Empty;

    [Column("business_object_refs")] public JsonElement BusinessObjectRefs { get; set; } = JsonDefaults.Null;

    [Column("current_activity_ids")] public JsonElement CurrentActivityIds { get; set; } = JsonDefaults.Null;

    [Column("variables")] public JsonElement Variables { get; set; } = JsonDefaults.Null;

    [Column("creator_id")] public long CreatorId { get; set; }

    [Column("status")] public string Status { get; set; } = "RUNNING";

    [Column("priority")] public int Priority { get; set; }

    [Column("started_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime StartedAt { get; set; }

    [Column("ended_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? EndedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("flow_task")]
public sealed class FlowTaskRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("instance_id")] public long InstanceId { get; set; }

    [Column("activity_id")] public string ActivityId { get; set; } = string.Empty;

    [Column("activity_type")] public string ActivityType { get; set; } = string.Empty;

    [Column("activity_name")] public string? ActivityName { get; set; }

    [Column("role_ref")] public string? RoleRef { get; set; }

    [Column("behavior_ref")] public string? BehaviorRef { get; set; }

    [Column("sub_flow_ref")] public string? SubFlowRef { get; set; }

    [Column("assignee_id")] public long? AssigneeId { get; set; }

    [Column("assignee_name")] public string? AssigneeName { get; set; }

    [Column("status")] public string Status { get; set; } = "TODO";

    [Column("action")] public string? Action { get; set; }

    [Column("comment")] public string? Comment { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("claimed_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? ClaimedAt { get; set; }

    [Column("done_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? DoneAt { get; set; }

    [Column("deadline")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? Deadline { get; set; }
}

[Table("flow_history")]
public sealed class FlowHistoryRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("instance_id")] public long InstanceId { get; set; }

    [Column("activity_id")] public string? ActivityId { get; set; }

    [Column("activity_name")] public string? ActivityName { get; set; }

    [Column("operator_id")] public long? OperatorId { get; set; }

    [Column("operator_name")] public string? OperatorName { get; set; }

    [Column("action")] public string? Action { get; set; }

    [Column("comment")] public string? Comment { get; set; }

    [Column("from_activity")] public string? FromActivity { get; set; }

    [Column("to_activity")] public string? ToActivity { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }
}
