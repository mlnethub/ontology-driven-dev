using System.Text.Json.Nodes;
using TechBase.Core.Security;
using TechBase.Data;

namespace TechBase.Core.Capabilities;

public enum CapabilityKind
{
    /// <summary>只读查询（M2 QUERY / M7）。</summary>
    Query,

    /// <summary>改状态的行为（M2 COMMAND）。</summary>
    Behavior,
}

/// <summary>能力执行上下文：能力层单点实现，HTTP / MCP / AI 对话共用。</summary>
public sealed class CapabilityContext
{
    /// <summary>
    /// 业务数据会话（SDK / PostgREST）。能力实现统一走它：
    /// 读用 typed model + 过滤器，写用 SQL 函数 + RPC。
    /// </summary>
    public TenantData? Data { get; init; }

    /// <summary>
    /// 懒开一个 Npgsql 租户会话 —— **只给 AI 只读 SQL 用**（任意 SELECT 没有 PostgREST 等价物）。
    /// 业务能力一律不碰它：绝大多数请求根本不会建这条连接。
    /// 同一请求内多次调用只开一次，由请求方负责释放。
    /// </summary>
    public required Func<CancellationToken, Task<DbSession>> OpenDbAsync { get; init; }

    public required RequestIdentity Identity { get; init; }

    public required UserContext User { get; init; }

    public required IServiceProvider Services { get; init; }

    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// 能力返回值即渲染协议（架构文档 §9.8）：text / table / chart / action。
/// HTTP 端点只取其中的数据，MCP 与 AI 对话直接按渲染协议输出。
/// </summary>
public sealed record CapabilityResult(string Type, JsonNode Payload, string? Summary = null)
{
    public static CapabilityResult Text(string text) => new("text", new JsonObject { ["text"] = text }, text);

    public static CapabilityResult Table(JsonArray columns, JsonArray rows, long total, string? summary = null)
        => new(
            "table",
            new JsonObject
            {
                ["columns"] = columns,
                ["rows"] = rows,
                ["total"] = total,
            },
            summary);

    public static CapabilityResult Chart(string chartType, string title, JsonArray categories, JsonArray series, string? summary = null)
        => new(
            "chart",
            new JsonObject
            {
                ["chart_type"] = chartType,
                ["title"] = title,
                ["categories"] = categories,
                ["series"] = series,
            },
            summary);

    public static CapabilityResult Action(string label, string? path, string? behavior, string? description)
        => new(
            "action",
            new JsonObject
            {
                ["label"] = label,
                ["path"] = path,
                ["behavior"] = behavior,
                ["description"] = description,
            },
            label);
}

/// <summary>一个可被 HTTP / MCP / AI 复用的业务能力。</summary>
public sealed class Capability
{
    /// <summary>稳定 id，形如 customer.list / customer.submit。</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required CapabilityKind Kind { get; init; }

    /// <summary>所需权限码；空串表示仅登录。</summary>
    public required string PermissionCode { get; init; }

    public required string Description { get; init; }

    /// <summary>JSON Schema（同时用于 MCP 工具入参与 OpenAI function calling）。</summary>
    public required JsonNode InputSchema { get; init; }

    /// <summary>对应 M2 行为 id（用于追溯与 prompt 语义）。</summary>
    public string? BehaviorRef { get; init; }

    public required Func<JsonObject, CapabilityContext, Task<CapabilityResult>> Invoke { get; init; }

    public bool IsWrite => Kind == CapabilityKind.Behavior;
}

public interface ICapabilityRegistry
{
    IReadOnlyList<Capability> All { get; }

    Capability? Find(string id);

    /// <summary>当前用户可用的能力；includeBehaviors=false 时只给只读能力。</summary>
    IReadOnlyList<Capability> ForUser(UserContext user, bool includeBehaviors);
}
