using System.Text.Json;
using System.Text.Json.Nodes;
using TechBase.Data;
using TechBase.Data.Models;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;

namespace TechBase.Core.Ai;

/// <summary>
/// 会话与消息读取（chat_sessions / chat_messages）：走 PostgREST，受租户 RLS 约束。
/// 返回形状与迁移前保持一致（字典 + 同样的键）。
/// </summary>
public sealed class ChatSessionService : IChatSessionService
{
    /// <summary>会话列表：当前用户的会话，按最近更新排序，最多 50 条。</summary>
    public async Task<List<Dictionary<string, object?>>> ListAsync(
        TenantData data,
        long userId,
        CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<ChatSessionRow>()
            .Select("id,title,created_at,updated_at")
            .Filter("user_id", Operator.Equals, userId)
            .Order("updated_at", Ordering.Descending, NullPosition.First)
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(50)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return rows.Models
            .Select(row => new Dictionary<string, object?>
            {
                ["id"] = row.Id,
                ["title"] = row.Title,
                ["created_at"] = row.CreatedAt,
                ["updated_at"] = row.UpdatedAt,
            })
            .ToList();
    }

    /// <summary>
    /// 会话消息：先查会话归属（原 EXISTS 子查询拆成两次查询），再按 session_id 取消息。
    /// 会话不属于当前用户时返回空列表 —— 与迁移前 EXISTS 过滤的结果一致。
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> MessagesAsync(
        TenantData data,
        long userId,
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!await SessionOwnedAsync(data, userId, sessionId, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var rows = await data.Table<ChatMessageRow>()
            .Select("id,role,content,renders,created_at")
            .Filter("session_id", Operator.Equals, sessionId)
            .Order("id", Ordering.Ascending, NullPosition.First)
            .Limit(200)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return rows.Models
            .Select(row => new Dictionary<string, object?>
            {
                ["id"] = row.Id,
                ["role"] = row.Role,
                ["content"] = row.Content,
                // jsonb 原样输出为 JSON 数组（不是 JSON 文本）：前端直接对它 .map(...) 渲染，
                // 给字符串的话加载历史会话会抛 TypeError。
                ["renders"] = Renders(row.Renders),
                ["created_at"] = row.CreatedAt,
            })
            .ToList();
    }

    /// <summary>会话是否属于该用户（同一租户内）。</summary>
    internal static async Task<bool> SessionOwnedAsync(
        TenantData data,
        long userId,
        long sessionId,
        CancellationToken cancellationToken)
    {
        var rows = await data.Table<ChatSessionRow>()
            .Select("id")
            .Filter("id", Operator.Equals, sessionId)
            .Filter("user_id", Operator.Equals, userId)
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return rows.Models.Any();
    }

    private static JsonNode Renders(JsonElement element)
        => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new JsonArray()
            : JsonNode.Parse(element.GetRawText()) ?? new JsonArray();
}
