using System.Text.Json.Serialization;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

/// <summary>
/// 流程域读侧视图模型（migrations/005_flow_api.sql）。
/// 视图一律 security_invoker，RLS 继续按租户兜底；列名与视图列一一对应、顺序一致，
/// 行字典的键就是列名。
/// </summary>
[Table("v_flow_instances")]
public sealed class FlowInstanceViewRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("def_id")] public long DefId { get; set; }

    [Column("business_key")] public string BusinessKey { get; set; } = string.Empty;

    [Column("creator_id")] public long CreatorId { get; set; }

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("started_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime StartedAt { get; set; }

    [Column("ended_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? EndedAt { get; set; }

    [Column("def_name")] public string DefName { get; set; } = string.Empty;

    [Column("def_code")] public string DefCode { get; set; } = string.Empty;
}

/// <summary>任务列表视图（flow_task ⋈ flow_instance）。</summary>
[Table("v_flow_tasks")]
public sealed class FlowTaskViewRow : BaseModel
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

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("action")] public string? Action { get; set; }

    [Column("comment")] public string? Comment { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("claimed_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? ClaimedAt { get; set; }

    [Column("done_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? DoneAt { get; set; }

    [Column("deadline")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? Deadline { get; set; }

    [Column("business_key")] public string BusinessKey { get; set; } = string.Empty;
}

/// <summary>工作台待办视图（flow_task ⋈ flow_instance ⟕ customer_application）。</summary>
[Table("v_workbench_todo")]
public sealed class WorkbenchTodoViewRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("instance_id")] public long InstanceId { get; set; }

    [Column("activity_id")] public string ActivityId { get; set; } = string.Empty;

    [Column("activity_type")] public string ActivityType { get; set; } = string.Empty;

    [Column("activity_name")] public string? ActivityName { get; set; }

    [Column("role_ref")] public string? RoleRef { get; set; }

    [Column("assignee_id")] public long? AssigneeId { get; set; }

    [Column("assignee_name")] public string? AssigneeName { get; set; }

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("action")] public string? Action { get; set; }

    [Column("comment")] public string? Comment { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("business_key")] public string BusinessKey { get; set; } = string.Empty;

    [Column("started_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime StartedAt { get; set; }

    [Column("customer_name")] public string? CustomerName { get; set; }

    [Column("customer_no")] public string? CustomerNo { get; set; }

    [Column("applicant_name")] public string? ApplicantName { get; set; }
}

/// <summary>工作台已办视图（列集与待办不同：多 done_at，少 started_at / applicant_name）。</summary>
[Table("v_workbench_done")]
public sealed class WorkbenchDoneViewRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("instance_id")] public long InstanceId { get; set; }

    [Column("activity_id")] public string ActivityId { get; set; } = string.Empty;

    [Column("activity_type")] public string ActivityType { get; set; } = string.Empty;

    [Column("activity_name")] public string? ActivityName { get; set; }

    [Column("role_ref")] public string? RoleRef { get; set; }

    [Column("assignee_id")] public long? AssigneeId { get; set; }

    [Column("assignee_name")] public string? AssigneeName { get; set; }

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("action")] public string? Action { get; set; }

    [Column("comment")] public string? Comment { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("done_at")] [JsonConverter(typeof(NullableUtcDateTimeConverter))] public DateTime? DoneAt { get; set; }

    [Column("business_key")] public string BusinessKey { get; set; } = string.Empty;

    [Column("customer_name")] public string? CustomerName { get; set; }

    [Column("customer_no")] public string? CustomerNo { get; set; }
}
