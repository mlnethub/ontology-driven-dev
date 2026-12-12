using System.Text.Json.Serialization;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

/// <summary>
/// 客户申请域读侧视图模型（migrations/006_customer_api.sql）。
/// 视图一律 security_invoker，RLS 继续按租户兜底；列名与视图列一一对应、顺序一致。
/// </summary>
[Table("v_customer_applications")]
public sealed class CustomerApplicationViewRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("customer_no")] public string CustomerNo { get; set; } = string.Empty;

    [Column("customer_name")] public string CustomerName { get; set; } = string.Empty;

    [Column("customer_type")] public string? CustomerType { get; set; }

    [Column("industry")] public string? Industry { get; set; }

    [Column("contact_person")] public string? ContactPerson { get; set; }

    [Column("contact_phone")] public string? ContactPhone { get; set; }

    [Column("customer_level")] public string? CustomerLevel { get; set; }

    [Column("address")] public string? Address { get; set; }

    [Column("remark")] public string? Remark { get; set; }

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("applicant_id")] public long? ApplicantId { get; set; }

    [Column("applicant_name")] public string? ApplicantName { get; set; }

    [Column("instance_id")] public long? InstanceId { get; set; }

    [Column("created_by")] public long? CreatedBy { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_by")] public long? UpdatedBy { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

/// <summary>我的申请视图（customer_application ⟕ flow_instance）。</summary>
[Table("v_customer_requests")]
public sealed class CustomerRequestViewRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("customer_no")] public string CustomerNo { get; set; } = string.Empty;

    [Column("customer_name")] public string CustomerName { get; set; } = string.Empty;

    [Column("customer_type")] public string? CustomerType { get; set; }

    [Column("industry")] public string? Industry { get; set; }

    [Column("contact_person")] public string? ContactPerson { get; set; }

    [Column("contact_phone")] public string? ContactPhone { get; set; }

    [Column("customer_level")] public string? CustomerLevel { get; set; }

    [Column("address")] public string? Address { get; set; }

    [Column("remark")] public string? Remark { get; set; }

    [Column("status")] public string Status { get; set; } = string.Empty;

    [Column("applicant_id")] public long? ApplicantId { get; set; }

    [Column("applicant_name")] public string? ApplicantName { get; set; }

    [Column("instance_id")] public long? InstanceId { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }

    [Column("flow_status")] public string? FlowStatus { get; set; }
}
