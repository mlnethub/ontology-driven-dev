using System.Text.Json;
using System.Text.Json.Serialization;

namespace TechBase.Data.Models;

/// <summary>
/// timestamptz 列的 UTC 归一。
///
/// PostgREST 回的是带偏移的 ISO 文本（如 <c>2026-12-12T13:01:32.69+00:00</c>），
/// System.Text.Json 默认把它解析成 <c>Kind=Local</c> 的 <see cref="DateTime"/>，
/// 再序列化出去就成了本地偏移（<c>+08:00</c>）。迁移前 Npgsql 给的是 <c>Kind=Utc</c>，
/// 线上一直是 <c>…Z</c> —— 而前端是**直接把这些字段当字符串显示**的（表格里的发起时间 /
/// 创建时间），偏移一变用户看到的时间就变了。
///
/// 这里统一：读进来一律 UTC（<c>Kind=Utc</c>），写出去保持 <c>…Z</c>。
/// 没有偏移的文本按 UTC 处理，不做「当作本地时间」的猜测。
/// </summary>
public sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => ToUtc(reader.GetDateTime());

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(ToUtc(value));

    internal static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}

/// <summary><see cref="DateTime"/>? 版本（可空列）。</summary>
public sealed class NullableUtcDateTimeConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.Null ? null : UtcDateTimeConverter.ToUtc(reader.GetDateTime());

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(UtcDateTimeConverter.ToUtc(value.Value));
    }
}
