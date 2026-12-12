using System.Text.Json;
using System.Text.Json.Serialization;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace TechBase.Data.Models;

[Table("customer_application")]
public sealed class CustomerApplicationRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("customer_no")] public string CustomerNo { get; set; } = string.Empty;

    [Column("customer_name")] public string CustomerName { get; set; } = string.Empty;

    [Column("customer_type")] public string? CustomerType { get; set; }

    [Column("industry")] public string? Industry { get; set; }

    [Column("contact_person")] public string? ContactPerson { get; set; }

    [Column("contact_phone")] public string? ContactPhone { get; set; }

    [Column("customer_level")] public string? CustomerLevel { get; set; }

    [Column("address")] public string? Address { get; set; }

    [Column("remark")] public string? Remark { get; set; }

    [Column("status")] public string Status { get; set; } = "草稿";

    [Column("applicant_id")] public long? ApplicantId { get; set; }

    [Column("applicant_name")] public string? ApplicantName { get; set; }

    [Column("instance_id")] public long? InstanceId { get; set; }

    [Column("created_by")] public long? CreatedBy { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_by")] public long? UpdatedBy { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }

    [Column("flag")] public short Flag { get; set; }
}

[Table("audit_logs")]
public sealed class AuditLogRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("user_id")] public long? UserId { get; set; }

    [Column("username")] public string? Username { get; set; }

    [Column("action")] public string? Action { get; set; }

    [Column("detail")] public string? Detail { get; set; }

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }
}

[Table("ai_config")]
public sealed class AiConfigRow : BaseModel
{
    [PrimaryKey("tenant_id", false)]
    [Column("tenant_id")] public Guid TenantId { get; set; }

    /// <summary>列名 base_url；属性名避开 BaseModel.BaseUrl。</summary>
    [Column("base_url")] public string ApiBaseUrl { get; set; } = string.Empty;

    [Column("api_key")] public string ApiKey { get; set; } = string.Empty;

    [Column("model_id")] public string ModelId { get; set; } = string.Empty;

    [Column("max_tokens")] public int MaxTokens { get; set; }

    [Column("enabled")] public bool Enabled { get; set; }

    [Column("updated_by")] public long? UpdatedBy { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("chat_sessions")]
public sealed class ChatSessionRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("user_id")] public long UserId { get; set; }

    [Column("title")] public string Title { get; set; } = "新会话";

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }

    [Column("updated_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime UpdatedAt { get; set; }
}

[Table("chat_messages")]
public sealed class ChatMessageRow : BaseModel
{
    [PrimaryKey("id", false)]
    [Column("id")] public long Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    [Column("session_id")] public long SessionId { get; set; }

    [Column("role")] public string Role { get; set; } = string.Empty;

    [Column("content")] public string Content { get; set; } = string.Empty;

    [Column("renders")] public JsonElement Renders { get; set; } = JsonDefaults.Null;

    [Column("tool_calls")] public JsonElement ToolCalls { get; set; } = JsonDefaults.Null;

    [Column("created_at")] [JsonConverter(typeof(UtcDateTimeConverter))] public DateTime CreatedAt { get; set; }
}
