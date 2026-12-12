using System.Text.Json;

namespace TechBase.Data.Models;

/// <summary>
/// jsonb 列的默认值。
///
/// ⚠️ 必须给 <see cref="JsonElement"/> 属性一个「已定义」的初值：
/// Supabase SDK 在构造 <c>ModeledResponse&lt;T&gt;</c> 时会把模型**重新序列化一遍**
/// （为了填 <c>Response.Content</c>），而 <c>default(JsonElement)</c> 的
/// <c>ValueKind</c> 是 <c>Undefined</c>，System.Text.Json 写它会抛
/// <see cref="InvalidOperationException"/>。
///
/// 后果：只要某次查询没有 select 某个 jsonb 列（列表页几乎必然如此），
/// 整条请求就 500（实测 <c>GET /api/flow/definitions</c>）。所以统一初始化成 JSON null。
///
/// 这里的 <see cref="JsonDocument"/> 是进程级静态、故意不释放 —— 元素引用着它，
/// 释放后元素就失效了。
/// </summary>
internal static class JsonDefaults
{
    private static readonly JsonDocument NullDocument = JsonDocument.Parse("null");

    /// <summary>JSON <c>null</c>（<c>ValueKind == Null</c>，可安全序列化）。</summary>
    public static JsonElement Null => NullDocument.RootElement;
}
