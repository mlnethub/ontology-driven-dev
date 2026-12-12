using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using TechBase.Core.Ai;
using TechBase.Shared;
using Xunit;

namespace TechBase.Tests.Ai;

/// <summary>
/// OpenAI 兼容客户端判据：SSE 分片解析、delta.tool_calls 累积、非流式回退与错误提示。全部离线。
/// </summary>
public class OpenAiClientTests
{
    private static readonly AiModelConfig Config = new("https://llm.example.com/v1", "sk-test", "deepseek-chat", 2048);

    private static OpenAiClient CreateClient(HttpMessageHandler handler)
        => new(new HttpClient(handler), Options.Create(new AiOptions()));

    [Fact]
    public async Task StreamAsync_ParsesTextAndAccumulatesToolCalls()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"choices":[{"delta":{"content":"你好"}}]}

                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"customer_list","arguments":"{\"keyword\":"}}]}}]}

                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"张三\"}"}}]},"finish_reason":"tool_calls"}]}

                data: [DONE]

                """.ReplaceLineEndings("\n"),
                Encoding.UTF8,
                "text/event-stream"),
        });

        var chunks = new List<ModelChunk>();
        await foreach (var chunk in CreateClient(handler).StreamAsync(Config, new JsonArray(), null))
        {
            chunks.Add(chunk);
        }

        Assert.All(chunks, c => Assert.Null(c.Error));
        Assert.Contains(chunks, c => c.Text == "你好");

        var last = chunks[^1];
        Assert.Equal("tool_calls", last.FinishReason);
        var call = Assert.Single(last.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("customer_list", call.Name);
        Assert.Equal("{\"keyword\":\"张三\"}", call.Arguments);
    }

    [Fact]
    public async Task StreamAsync_FallsBackToNonStreaming_WhenStreamUnsupported()
    {
        var handler = new StubHandler(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"stream\":true"))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"stream not supported\"}}"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"非流式回复\"},\"finish_reason\":\"stop\"}]}"),
            };
        });

        var chunks = new List<ModelChunk>();
        await foreach (var chunk in CreateClient(handler).StreamAsync(Config, new JsonArray(), null))
        {
            chunks.Add(chunk);
        }

        var result = Assert.Single(chunks);
        Assert.Null(result.Error);
        Assert.Equal("非流式回复", result.Text);
    }

    [Fact]
    public async Task StreamAsync_ReportsHttpError_InChinese()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"invalid api key\"}}"),
        });

        var chunks = new List<ModelChunk>();
        await foreach (var chunk in CreateClient(handler).StreamAsync(Config, new JsonArray(), null))
        {
            chunks.Add(chunk);
        }

        var result = Assert.Single(chunks);
        Assert.NotNull(result.Error);
        Assert.Contains("大模型调用失败", result.Error, StringComparison.Ordinal);
        Assert.Contains("invalid api key", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteAsync_ReturnsContent()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"正常\"}}]}"),
        });

        var reply = await CreateClient(handler).CompleteAsync(Config, "请只回复两个字：正常", 32);

        Assert.Equal("正常", reply);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
