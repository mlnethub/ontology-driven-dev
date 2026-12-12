using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using TechBase.Shared;

namespace TechBase.Core.Ai;

/// <summary>运行期模型参数：Base URL + API Key + 模型 ID 全部来自配置。</summary>
public sealed record AiModelConfig(string BaseUrl, string ApiKey, string ModelId, int MaxTokens);

/// <summary>模型请求的一次工具调用。</summary>
public sealed record ModelToolCall(string Id, string Name, string Arguments);

/// <summary>模型流式分片。Error 非空表示本轮调用失败，编排层据此收口。</summary>
public sealed record ModelChunk(string? Text, IReadOnlyList<ModelToolCall> ToolCalls, string? FinishReason, string? Error)
{
    public static ModelChunk Fault(string error) => new(null, [], null, error);
}

/// <summary>
/// OpenAI 兼容客户端（架构文档 §9.2）：
/// POST {baseUrl}/chat/completions；stream=true 时解析 SSE 的 data: 分片
/// （choices[0].delta.content 与 delta.tool_calls，data: [DONE] 结束），
/// 必要时回退到非流式调用。
/// </summary>
public sealed class OpenAiClient
{
    private readonly HttpClient _http;
    private readonly AiOptions _options;

    public OpenAiClient(HttpClient http, IOptions<AiOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    /// <summary>
    /// 流式调用。返回的分片里 ToolCalls 是「到目前为止累积的全部工具调用」，
    /// 调用方只要看最后一批即可拿到完整参数。
    /// </summary>
    public async IAsyncEnumerable<ModelChunk> StreamAsync(
        AiModelConfig config,
        JsonArray messages,
        JsonArray? tools,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HttpResponseMessage? response = null;
        string? failure = null;
        try
        {
            response = await _http.SendAsync(
                BuildRequest(config, messages, tools, stream: true),
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            failure = $"无法连接大模型服务：{ex.Message}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            failure = "请求大模型服务超时。";
        }

        if (failure is not null)
        {
            yield return ModelChunk.Fault(failure);
            yield break;
        }

        var res = response!;
        if (!res.IsSuccessStatusCode)
        {
            var detail = await ReadErrorDetailAsync(res, cancellationToken).ConfigureAwait(false);
            if (IsStreamUnsupported(res.StatusCode))
            {
                // 供应商不支持流式：回退到非流式
                yield return await CompleteCoreAsync(config, messages, tools, cancellationToken).ConfigureAwait(false);
                yield break;
            }

            yield return ModelChunk.Fault($"大模型调用失败（HTTP {(int)res.StatusCode}）：{detail}");
            yield break;
        }

        await foreach (var chunk in ParseStreamAsync(res, cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>最小非流式调用：连通性测试用。</summary>
    public async Task<string> CompleteAsync(
        AiModelConfig config,
        string prompt,
        int maxTokens,
        CancellationToken cancellationToken = default)
    {
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = prompt,
            },
        };

        var scoped = config with { MaxTokens = maxTokens > 0 ? maxTokens : 32 };
        var chunk = await CompleteCoreAsync(scoped, messages, null, cancellationToken).ConfigureAwait(false);
        if (chunk.Error is not null)
        {
            throw new BusinessException(chunk.Error, ErrorCodes.BusinessError);
        }

        return chunk.Text ?? string.Empty;
    }

    private async Task<ModelChunk> CompleteCoreAsync(
        AiModelConfig config,
        JsonArray messages,
        JsonArray? tools,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        string? failure = null;
        try
        {
            response = await _http.SendAsync(
                BuildRequest(config, messages, tools, stream: false),
                HttpCompletionOption.ResponseContentRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            failure = $"无法连接大模型服务：{ex.Message}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            failure = "请求大模型服务超时。";
        }

        if (failure is not null)
        {
            return ModelChunk.Fault(failure);
        }

        using var res = response!;
        var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            return ModelChunk.Fault($"大模型调用失败（HTTP {(int)res.StatusCode}）：{Summarize(body)}");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return ModelChunk.Fault("大模型返回的内容不是合法 JSON。");
        }

        var choice = root?["choices"]?[0];
        var message = choice?["message"] as JsonObject;
        var text = AsString(message?["content"]);
        var calls = ParseToolCalls(message?["tool_calls"] as JsonArray);
        var finishReason = AsString(choice?["finish_reason"]);
        return new ModelChunk(text, calls, finishReason, null);
    }

    private async IAsyncEnumerable<ModelChunk> ParseStreamAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var owned = response;
        await using var stream = await owned.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var calls = new SortedDictionary<int, ToolCallAccumulator>();
        var received = false;

        while (true)
        {
            string? line = null;
            string? failure = null;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }

            if (failure is not null)
            {
                yield return ModelChunk.Fault($"读取大模型流失败：{failure}");
                yield break;
            }

            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data.Length == 0)
            {
                continue;
            }

            if (data == "[DONE]")
            {
                break;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(data);
            }
            catch (JsonException)
            {
                continue;
            }

            received = true;
            var choice = node?["choices"]?[0];
            var delta = choice?["delta"] as JsonObject;
            var text = AsString(delta?["content"]);
            var finishReason = AsString(choice?["finish_reason"]);
            AccumulateToolCalls(calls, delta?["tool_calls"] as JsonArray);
            yield return new ModelChunk(text, Snapshot(calls), finishReason, null);
        }

        if (!received)
        {
            yield return ModelChunk.Fault("大模型没有返回任何内容，请检查模型配置。");
        }
    }

    private HttpRequestMessage BuildRequest(AiModelConfig config, JsonArray messages, JsonArray? tools, bool stream)
    {
        var url = $"{config.BaseUrl.TrimEnd('/')}/chat/completions";
        var payload = new JsonObject
        {
            ["model"] = config.ModelId,
            ["messages"] = messages.DeepClone(),
            ["max_tokens"] = config.MaxTokens > 0 ? config.MaxTokens : _options.MaxTokens,
            ["temperature"] = 0.2,
            ["stream"] = stream,
        };

        if (tools is { Count: > 0 })
        {
            payload["tools"] = tools.DeepClone();
            payload["tool_choice"] = "auto";
        }

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
        }

        return request;
    }

    private static void AccumulateToolCalls(SortedDictionary<int, ToolCallAccumulator> calls, JsonArray? array)
    {
        if (array is null)
        {
            return;
        }

        var position = 0;
        foreach (var item in array)
        {
            if (item is not JsonObject node)
            {
                position++;
                continue;
            }

            var index = position;
            if (node["index"] is { } indexNode && indexNode.GetValueKind() == JsonValueKind.Number)
            {
                index = indexNode.GetValue<int>();
            }

            if (!calls.TryGetValue(index, out var accumulator))
            {
                accumulator = new ToolCallAccumulator();
                calls[index] = accumulator;
            }

            var id = AsString(node["id"]);
            if (!string.IsNullOrEmpty(id))
            {
                accumulator.Id = id;
            }

            var function = node["function"] as JsonObject;
            var name = AsString(function?["name"]);
            if (!string.IsNullOrEmpty(name))
            {
                accumulator.Name = name;
            }

            var arguments = AsString(function?["arguments"]);
            if (!string.IsNullOrEmpty(arguments))
            {
                accumulator.Arguments.Append(arguments);
            }

            position++;
        }
    }

    private static IReadOnlyList<ModelToolCall> Snapshot(SortedDictionary<int, ToolCallAccumulator> calls)
        => calls.Values
            .Select(c => new ModelToolCall(c.Id, c.Name, c.Arguments.ToString()))
            .ToList();

    private static List<ModelToolCall> ParseToolCalls(JsonArray? array)
    {
        var result = new List<ModelToolCall>();
        if (array is null)
        {
            return result;
        }

        foreach (var item in array)
        {
            if (item is not JsonObject node)
            {
                continue;
            }

            var function = node["function"] as JsonObject;
            result.Add(new ModelToolCall(
                AsString(node["id"]) ?? string.Empty,
                AsString(function?["name"]) ?? string.Empty,
                AsString(function?["arguments"]) ?? "{}"));
        }

        return result;
    }

    private static async Task<string> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return "无响应内容";
        }

        try
        {
            var root = JsonNode.Parse(body);
            var message = AsString(root?["error"]?["message"]);
            if (!string.IsNullOrEmpty(message))
            {
                return message;
            }
        }
        catch (JsonException)
        {
            // 落回原始文本
        }

        return Summarize(body);
    }

    private static string Summarize(string body)
    {
        var text = body.Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    private static bool IsStreamUnsupported(HttpStatusCode status) => status is
        HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
        or HttpStatusCode.UnprocessableEntity;

    private static string? AsString(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        return node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();
    }
}
