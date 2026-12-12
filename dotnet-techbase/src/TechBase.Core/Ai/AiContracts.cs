using System.Text.Json.Nodes;
using TechBase.Core.Capabilities;
using TechBase.Data;

namespace TechBase.Core.Ai;

/// <summary>
/// SSE 消息片段（架构文档 §9.9 / §14.2）：
/// message_start → delta → tool_call → tool_result → render_payload → message_end。
/// 前端按 Event 分派，Data 已是最终 JSON 形状（snake_case 字段名）。
/// </summary>
public sealed record ChatEvent(string Event, JsonNode Data)
{
    public const string MessageStartEvent = "message_start";
    public const string DeltaEvent = "delta";
    public const string ToolCallEvent = "tool_call";
    public const string ToolResultEvent = "tool_result";
    public const string RenderPayloadEvent = "render_payload";
    public const string MessageEndEvent = "message_end";

    /// <summary>写操作被拒时的统一话术（架构文档 §10.2）。</summary>
    public const string ReadOnlyDeniedText =
        "当前 AI 对话能力仅支持只读查询，不具备新增、修改、删除权限。请通过系统固定业务页面执行对应操作。";

    public static ChatEvent Start(string messageId, long sessionId) => new(
        MessageStartEvent,
        new JsonObject
        {
            ["message_id"] = messageId,
            ["session_id"] = sessionId,
        });

    public static ChatEvent TextDelta(string text) => new(
        DeltaEvent,
        new JsonObject { ["text"] = text });

    public static ChatEvent ToolCall(string id, string name, JsonNode? arguments, string summary) => new(
        ToolCallEvent,
        new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["arguments"] = arguments ?? new JsonObject(),
            ["summary"] = summary,
        });

    public static ChatEvent ToolResult(string id, string name, bool ok, string summary) => new(
        ToolResultEvent,
        new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["ok"] = ok,
            ["summary"] = summary,
        });

    public static ChatEvent Render(string type, JsonNode payload) => new(
        RenderPayloadEvent,
        new JsonObject
        {
            ["type"] = type,
            ["payload"] = payload,
        });

    public static ChatEvent End(string messageId, string finishReason) => new(
        MessageEndEvent,
        new JsonObject
        {
            ["message_id"] = messageId,
            ["finish_reason"] = finishReason,
        });
}

/// <summary>一次对话请求。</summary>
public sealed record AiChatRequest(long? SessionId, string Message);

public interface IAiChatService
{
    IAsyncEnumerable<ChatEvent> StreamAsync(
        AiChatRequest request,
        CapabilityContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>大模型配置视图：api_key 只回掩码，绝不回明文。</summary>
public sealed record AiConfigView(string BaseUrl, string ApiKeyMasked, string ModelId, int MaxTokens, bool Enabled);

/// <summary>大模型配置更新：ApiKey 为 null/空表示不改动已保存的密钥。</summary>
public sealed record AiConfigUpdate(string BaseUrl, string? ApiKey, string ModelId, int? MaxTokens);

public sealed record AiTestResult(bool Ok, long LatencyMs, string? Reply, string? Error);

public interface IAiConfigService
{
    Task<AiConfigView> GetAsync(TenantData data, CancellationToken cancellationToken = default);

    Task UpdateAsync(TenantData data, AiConfigUpdate input, long userId, CancellationToken cancellationToken = default);

    Task<AiTestResult> TestAsync(TenantData data, AiConfigUpdate? input, CancellationToken cancellationToken = default);
}

/// <summary>会话与消息读取。</summary>
public interface IChatSessionService
{
    Task<List<Dictionary<string, object?>>> ListAsync(TenantData data, long userId, CancellationToken cancellationToken = default);

    Task<List<Dictionary<string, object?>>> MessagesAsync(
        TenantData data,
        long userId,
        long sessionId,
        CancellationToken cancellationToken = default);
}

/// <summary>运行期生效的大模型设置（ai_config 表优先，AiOptions 兜底）。</summary>
public sealed record AiSettings(string BaseUrl, string ApiKey, string ModelId, int MaxTokens, bool Enabled)
{
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ModelId);
}

/// <summary>内部使用：给编排层拿明文配置（仅在进程内使用，不出接口）。</summary>
public interface IAiSettingsProvider
{
    Task<AiSettings> ResolveAsync(TenantData data, CancellationToken cancellationToken = default);
}
