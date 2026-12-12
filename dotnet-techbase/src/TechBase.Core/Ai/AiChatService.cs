using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Core.Services;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;
using Operator = Supabase.Postgrest.Constants.Operator;
using Ordering = Supabase.Postgrest.Constants.Ordering;
using NullPosition = Supabase.Postgrest.Constants.NullPosition;

namespace TechBase.Core.Ai;

/// <summary>
/// AI 编排（架构文档 §9）：系统提示词 + 只读工具 + 多轮 function calling，
/// 按 message_start / delta / tool_call / tool_result / render_payload / message_end 的顺序吐事件。
/// 全程跑在调用方给的 <see cref="CapabilityContext"/> 上（同一租户、同一 RLS 边界）。
/// </summary>
public sealed class AiChatService : IAiChatService
{
    private static readonly string[] WriteKeywords =
    [
        "新增", "添加", "创建", "录入", "登记", "修改", "更新", "编辑", "变更",
        "删除", "移除", "清空", "提交", "审批", "批准", "驳回", "退回", "保存",
        "作废", "关闭", "发起", "批量导入",
    ];

    private static readonly string[] ReadKeywords =
    [
        "查询", "查看", "浏览", "列出", "统计", "多少", "多少条", "搜索", "检索",
        "汇总", "分析", "明细", "列表", "展示", "对比", "排名", "分布",
    ];

    private readonly OpenAiClient _client;
    private readonly IAiSettingsProvider _settings;
    private readonly AiPromptBuilder _promptBuilder;
    private readonly ICapabilityRegistry _capabilities;
    private readonly ReadOnlySqlExecutor _executor;
    private readonly OntologyRegistry _registry;
    private readonly AiOptions _options;
    private readonly ILogger<AiChatService> _logger;

    public AiChatService(
        OpenAiClient client,
        IAiSettingsProvider settings,
        AiPromptBuilder promptBuilder,
        ICapabilityRegistry capabilities,
        ReadOnlySqlExecutor executor,
        OntologyRegistry registry,
        IOptions<AiOptions> options,
        ILogger<AiChatService> logger)
    {
        _client = client;
        _settings = settings;
        _promptBuilder = promptBuilder;
        _capabilities = capabilities;
        _executor = executor;
        _registry = registry;
        _options = options.Value;
        _logger = logger;
    }

    public async IAsyncEnumerable<ChatEvent> StreamAsync(
        AiChatRequest request,
        CapabilityContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var user = context.User;

        // 业务数据走 PostgREST（会话 / 消息 / 配置 / 审计）；
        // Npgsql 租户会话只在真的执行只读 SQL 时通过 context.OpenDbAsync 懒开。
        var data = context.Data ?? throw new BusinessException(
            "当前请求没有业务数据会话，AI 对话无法访问租户数据。",
            ErrorCodes.BusinessError);

        var settings = await _settings.ResolveAsync(data, cancellationToken).ConfigureAwait(false);
        if (!settings.Enabled || !settings.IsComplete)
        {
            throw new BusinessException(
                "请先在右上角配置大模型（Base URL、API Key 与模型 ID），再开始对话。",
                ErrorCodes.AiNotConfigured);
        }

        var message = (request.Message ?? string.Empty).Trim();
        if (message.Length == 0)
        {
            throw new BusinessException("请输入要提问的内容。", ErrorCodes.BusinessError);
        }

        var modelConfig = new AiModelConfig(settings.BaseUrl, settings.ApiKey, settings.ModelId, settings.MaxTokens);
        var capabilities = _capabilities.ForUser(user, _options.AllowWriteBehaviors);
        var capabilityMap = BuildCapabilityMap(capabilities);
        var tools = BuildToolSchemas(capabilities);
        var hasWriteTool = capabilities.Any(c => c.IsWrite);

        // 会话：没给就新建（标题取问题前 30 字）；给了必须属于当前用户
        var sessionId = request.SessionId is > 0
            ? request.SessionId.Value
            : await CreateSessionAsync(data, user.UserId, message, cancellationToken).ConfigureAwait(false);

        if (!await SessionOwnedAsync(data, user.UserId, sessionId, cancellationToken).ConfigureAwait(false))
        {
            throw new BusinessException("会话不存在或无权访问。", ErrorCodes.NotFound);
        }

        // 上下文：最近若干轮 user / assistant 文本
        var history = await LoadHistoryAsync(data, user.UserId, sessionId, cancellationToken).ConfigureAwait(false);
        await InsertUserMessageAsync(data, user.UserId, sessionId, message, cancellationToken).ConfigureAwait(false);

        var messageId = Guid.NewGuid().ToString();
        yield return ChatEvent.Start(messageId, sessionId);

        // 只读模式下，用户直接要求写操作：直接按固定话术收口
        if (!hasWriteTool && LooksLikeWriteIntent(message))
        {
            yield return ChatEvent.Render("text", new JsonObject { ["text"] = ChatEvent.ReadOnlyDeniedText });
            var action = AiPageMap.TryResolve(message);
            if (action is not null)
            {
                yield return ChatEvent.Render("action", action);
            }

            await SaveAssistantMessageAsync(
                data,
                user.UserId,
                sessionId,
                ChatEvent.ReadOnlyDeniedText,
                [],
                [],
                cancellationToken).ConfigureAwait(false);
            yield return ChatEvent.End(messageId, "stop");
            yield break;
        }

        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = _promptBuilder.Build(user, _options.AllowWriteBehaviors),
            },
        };

        foreach (var item in history)
        {
            messages.Add(new JsonObject
            {
                ["role"] = item.Role,
                ["content"] = item.Content,
            });
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = message,
        });

        var renders = new JsonArray();
        var toolCallRecords = new JsonArray();
        var assistantText = new StringBuilder();
        var finishReason = "stop";
        var maxRounds = _options.MaxToolRounds > 0 ? _options.MaxToolRounds : 4;

        // 工具轮次：最多 maxRounds 轮；最后一轮不带工具，强制模型给出最终答案
        for (var round = 0; round <= maxRounds; round++)
        {
            var useTools = round < maxRounds;
            var turnCalls = new List<ModelToolCall>();
            var turnText = new StringBuilder();
            string? modelError = null;

            await foreach (var chunk in _client.StreamAsync(modelConfig, messages, useTools ? tools : null, cancellationToken)
                               .ConfigureAwait(false))
            {
                if (chunk.Error is not null)
                {
                    modelError = chunk.Error;
                    break;
                }

                if (!string.IsNullOrEmpty(chunk.Text))
                {
                    turnText.Append(chunk.Text);
                    assistantText.Append(chunk.Text);
                    yield return ChatEvent.TextDelta(chunk.Text);
                }

                if (chunk.ToolCalls.Count > 0)
                {
                    turnCalls = chunk.ToolCalls.ToList();
                }

                if (!string.IsNullOrEmpty(chunk.FinishReason))
                {
                    finishReason = chunk.FinishReason!;
                }
            }

            if (modelError is not null)
            {
                var text = $"大模型调用失败：{modelError}";
                yield return ChatEvent.Render("text", new JsonObject { ["text"] = text });
                await SaveAssistantMessageAsync(data, user.UserId, sessionId, text, renders, toolCallRecords, cancellationToken)
                    .ConfigureAwait(false);
                yield return ChatEvent.End(messageId, "error");
                yield break;
            }

            if (turnCalls.Count == 0)
            {
                break;
            }

            // 记录本轮 assistant 的工具调用请求
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = turnText.Length > 0 ? turnText.ToString() : null,
                ["tool_calls"] = new JsonArray(turnCalls.Select(call => new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["arguments"] = call.Arguments,
                    },
                }).ToArray()),
            });

            foreach (var call in turnCalls)
            {
                var arguments = ParseArguments(call.Arguments);
                yield return ChatEvent.ToolCall(call.Id, call.Name, arguments.DeepClone(), "正在查询数据…");

                var outcome = await ExecuteToolAsync(
                    call.Name,
                    arguments,
                    context,
                    capabilityMap,
                    message,
                    cancellationToken).ConfigureAwait(false);

                await WriteToolAuditAsync(context, call.Name, arguments, cancellationToken).ConfigureAwait(false);

                yield return ChatEvent.ToolResult(call.Id, call.Name, outcome.Ok, outcome.Summary);

                if (outcome.Render is not null)
                {
                    renders.Add(outcome.Render.Data.DeepClone());
                    yield return outcome.Render;
                }

                toolCallRecords.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = arguments.DeepClone(),
                    ["ok"] = outcome.Ok,
                    ["summary"] = outcome.Summary,
                });

                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = call.Id,
                    ["content"] = outcome.Content,
                });
            }
        }

        await SaveAssistantMessageAsync(data, user.UserId, sessionId, assistantText.ToString(), renders, toolCallRecords, cancellationToken)
            .ConfigureAwait(false);
        yield return ChatEvent.End(messageId, finishReason);
    }

    private async Task<ToolOutcome> ExecuteToolAsync(
        string toolName,
        JsonObject arguments,
        CapabilityContext context,
        IReadOnlyDictionary<string, Capability> capabilityMap,
        string question,
        CancellationToken cancellationToken)
    {
        if (string.Equals(toolName, AiToolNames.ReadOnlySqlToolName, StringComparison.Ordinal))
        {
            return await ExecuteReadOnlySqlAsync(arguments, context, question, cancellationToken).ConfigureAwait(false);
        }

        if (capabilityMap.TryGetValue(toolName, out var capability))
        {
            try
            {
                var result = await capability.Invoke(arguments, context).ConfigureAwait(false);
                var summary = string.IsNullOrWhiteSpace(result.Summary) ? "执行完成" : result.Summary!;
                var content = new JsonObject
                {
                    ["text"] = summary,
                    ["payload"] = result.Payload.DeepClone(),
                };
                return new ToolOutcome(
                    true,
                    summary,
                    content.ToJsonString(),
                    ChatEvent.Render(result.Type, result.Payload.DeepClone()));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "能力工具 {Tool} 执行失败", toolName);
                var text = $"工具「{toolName}」执行失败：{ex.Message}";
                return ToolOutcome.Failure(text, text);
            }
        }

        // 未注册的工具：写意图给固定话术，其余提示未知工具
        if (LooksLikeWriteTool(toolName))
        {
            return ToolOutcome.Failure(ChatEvent.ReadOnlyDeniedText, ChatEvent.ReadOnlyDeniedText);
        }

        var unknown = $"未知工具「{toolName}」，无法执行。";
        return ToolOutcome.Failure(unknown, unknown);
    }

    private async Task<ToolOutcome> ExecuteReadOnlySqlAsync(
        JsonObject arguments,
        CapabilityContext context,
        string question,
        CancellationToken cancellationToken)
    {
        var sql = arguments["sql"]?.GetValue<string>() ?? string.Empty;
        var chartType = (arguments["chart_type"]?.GetValue<string>() ?? "none").Trim().ToLowerInvariant();

        try
        {
            // 只读 SQL 是唯一保留 Npgsql 租户连接的路径：连接懒开，用完由请求方释放。
            var db = await context.OpenDbAsync(cancellationToken).ConfigureAwait(false);
            var rows = await _executor.ExecuteAsync(db, sql, cancellationToken).ConfigureAwait(false);
            var render = BuildSqlRender(rows, chartType, question);
            var summary = $"查询到 {rows.Count} 行";
            var content = new JsonObject
            {
                ["text"] = summary,
                ["rows"] = BuildRowsJson(rows),
            };
            return new ToolOutcome(true, summary, content.ToJsonString(), render);
        }
        catch (BusinessException ex)
        {
            _logger.LogWarning(ex, "只读 SQL 被拒绝或执行失败");
            return ToolOutcome.Failure(ex.Message, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "只读 SQL 执行异常");
            var text = $"只读查询执行失败：{ex.Message}";
            return ToolOutcome.Failure(text, text);
        }
    }

    /// <summary>只读 SQL 结果 → table / chart 渲染块（架构文档 §9.6 / §9.8）。</summary>
    private ChatEvent BuildSqlRender(List<Dictionary<string, object?>> rows, string chartType, string question)
    {
        var labels = BuildColumnLabels();

        if ((chartType is "bar" or "line" or "pie") && rows.Count > 0)
        {
            var chart = BuildChart(rows, chartType, labels, question);
            if (chart is not null)
            {
                return chart;
            }
        }

        return BuildTable(rows, labels);
    }

    private ChatEvent BuildTable(List<Dictionary<string, object?>> rows, IReadOnlyDictionary<string, string> labels)
    {
        var columns = new JsonArray();
        var rowArray = new JsonArray();

        if (rows.Count > 0)
        {
            foreach (var key in rows[0].Keys)
            {
                columns.Add(new JsonObject
                {
                    ["key"] = key,
                    ["label"] = labels.TryGetValue(key, out var label) ? label : key,
                });
            }
        }

        foreach (var row in rows)
        {
            var item = new JsonObject();
            foreach (var pair in row)
            {
                item[pair.Key] = ToJsonNode(pair.Value);
            }

            rowArray.Add(item);
        }

        var payload = new JsonObject
        {
            ["columns"] = columns,
            ["rows"] = rowArray,
            ["total"] = rows.Count,
        };
        return ChatEvent.Render("table", payload);
    }

    /// <summary>图表：第一列为类别轴，其余数值列为序列；饼图取「第一列 + 第二列数值」。</summary>
    private ChatEvent? BuildChart(
        List<Dictionary<string, object?>> rows,
        string chartType,
        IReadOnlyDictionary<string, string> labels,
        string question)
    {
        var keys = rows[0].Keys.ToList();
        if (keys.Count < 2)
        {
            return null;
        }

        var categories = new JsonArray();
        foreach (var row in rows)
        {
            categories.Add(ToText(row[keys[0]]));
        }

        var series = new JsonArray();
        if (chartType == "pie")
        {
            var values = new JsonArray();
            foreach (var row in rows)
            {
                values.Add(ToNumber(row[keys[1]]));
            }

            series.Add(new JsonObject
            {
                ["name"] = labels.TryGetValue(keys[1], out var pieLabel) ? pieLabel : keys[1],
                ["data"] = values,
            });
        }
        else
        {
            for (var i = 1; i < keys.Count; i++)
            {
                var key = keys[i];
                if (!rows.Any(r => TryToNumber(r[key], out _)))
                {
                    continue;
                }

                var data = new JsonArray();
                foreach (var row in rows)
                {
                    data.Add(ToNumber(row[key]));
                }

                series.Add(new JsonObject
                {
                    ["name"] = labels.TryGetValue(key, out var label) ? label : key,
                    ["data"] = data,
                });
            }
        }

        if (series.Count == 0)
        {
            return null;
        }

        var payload = new JsonObject
        {
            ["chart_type"] = chartType,
            ["title"] = Truncate(question.Length > 0 ? question : "查询结果", 40),
            ["categories"] = categories,
            ["series"] = series,
        };
        return ChatEvent.Render("chart", payload);
    }

    private JsonArray BuildRowsJson(List<Dictionary<string, object?>> rows)
    {
        var array = new JsonArray();
        foreach (var row in rows.Take(50))
        {
            var item = new JsonObject();
            foreach (var pair in row)
            {
                item[pair.Key] = ToJsonNode(pair.Value);
            }

            array.Add(item);
        }

        return array;
    }

    /// <summary>字段中文标签：来自本体注册表的真实表结构（架构文档 §10.4）。</summary>
    private IReadOnlyDictionary<string, string> BuildColumnLabels()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _registry.ReadableTables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            foreach (var column in entry.Value.Columns)
            {
                if (!map.ContainsKey(column.Name))
                {
                    map[column.Name] = column.Label;
                }
            }
        }

        return map;
    }

    private static Dictionary<string, Capability> BuildCapabilityMap(IReadOnlyList<Capability> capabilities)
    {
        var map = new Dictionary<string, Capability>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
        {
            map[AiToolNames.ToToolName(capability.Id)] = capability;
        }

        return map;
    }

    /// <summary>能力 → OpenAI function schema。</summary>
    private static JsonArray BuildToolSchemas(IReadOnlyList<Capability> capabilities)
    {
        var array = new JsonArray();
        foreach (var capability in capabilities)
        {
            var parameters = capability.InputSchema?.DeepClone() as JsonObject ?? new JsonObject();
            if (!parameters.ContainsKey("type"))
            {
                parameters["type"] = "object";
            }

            array.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = AiToolNames.ToToolName(capability.Id),
                    ["description"] = capability.Description,
                    ["parameters"] = parameters,
                },
            });
        }

        array.Add(new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = AiToolNames.ReadOnlySqlToolName,
                ["description"] =
                    "自行构造只读 SQL 动态查询。适用于统计、聚合、按条件汇总、自定义列等没有现成 API 的场景；"
                    + "SQL 必须是单条 SELECT（可用 WITH ... SELECT），表名与字段名使用下划线命名，"
                    + "只允许访问只读白名单内的表。用户要求图表时设置 chart_type 为 bar / line / pie，否则用 none。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["sql"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "只读 SELECT 语句",
                        },
                        ["chart_type"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("none", "bar", "line", "pie"),
                            ["description"] = "渲染类型；用户要求图表时设置，否则 none",
                        },
                    },
                    ["required"] = new JsonArray("sql"),
                },
            },
        });

        return array;
    }

    /// <summary>新建会话：写入 + 返回新 id（写走 techbase.fn_ai_session_create）。</summary>
    private async Task<long> CreateSessionAsync(
        TenantData data,
        long userId,
        string message,
        CancellationToken cancellationToken)
    {
        var title = Truncate(message, 30);
        return await data.ScalarAsync<long>(
            "fn_ai_session_create",
            new Dictionary<string, object?>
            {
                ["p_user_id"] = userId,
                ["p_title"] = title,
            }).ConfigureAwait(false);
    }

    /// <summary>会话归属校验：会话必须属于当前用户（同一租户内）。</summary>
    private static async Task<bool> SessionOwnedAsync(
        TenantData data,
        long userId,
        long sessionId,
        CancellationToken cancellationToken)
        => await ChatSessionService.SessionOwnedAsync(data, userId, sessionId, cancellationToken).ConfigureAwait(false);

    /// <summary>插入用户消息（写走 techbase.fn_ai_message_append）。</summary>
    private static async Task InsertUserMessageAsync(
        TenantData data,
        long userId,
        long sessionId,
        string message,
        CancellationToken cancellationToken)
        => await data.ExecuteAsync(
            "fn_ai_message_append",
            new Dictionary<string, object?>
            {
                ["p_session_id"] = sessionId,
                ["p_user_id"] = userId,
                ["p_role"] = "user",
                ["p_content"] = message,
                ["p_renders"] = new JsonArray(),
                ["p_tool_calls"] = new JsonArray(),
            }).ConfigureAwait(false);

    /// <summary>
    /// 读历史：最近 10 条 user / assistant 文本（旧的 EXISTS 子查询拆成两次查询）。
    /// </summary>
    private static async Task<List<(string Role, string Content)>> LoadHistoryAsync(
        TenantData data,
        long userId,
        long sessionId,
        CancellationToken cancellationToken)
    {
        if (!await ChatSessionService.SessionOwnedAsync(data, userId, sessionId, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var rows = await data.Table<ChatMessageRow>()
            .Select("role,content")
            .Filter("session_id", Operator.Equals, sessionId)
            .Filter("role", Operator.In, new List<string> { "user", "assistant" })
            .Filter("content", Operator.NotEqual, string.Empty)
            .Order("id", Ordering.Descending, NullPosition.First)
            .Limit(10)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        return rows.Models
            .Select(row => (row.Role, row.Content))
            .Reverse()
            .ToList();
    }

    /// <summary>
    /// 保存助手消息 + 刷新会话 updated_at：两条写在同一个函数里，原子。
    /// 失败只记日志 —— 助手消息落库失败不该打断已经吐给前端的内容。
    /// </summary>
    private async Task SaveAssistantMessageAsync(
        TenantData data,
        long userId,
        long sessionId,
        string content,
        JsonArray renders,
        JsonArray toolCalls,
        CancellationToken cancellationToken)
    {
        try
        {
            await data.ExecuteAsync(
                "fn_ai_message_append",
                new Dictionary<string, object?>
                {
                    ["p_session_id"] = sessionId,
                    ["p_user_id"] = userId,
                    ["p_role"] = "assistant",
                    ["p_content"] = content,
                    ["p_renders"] = renders,
                    ["p_tool_calls"] = toolCalls,
                }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存助手消息失败");
        }
    }

    /// <summary>工具调用审计（架构文档 §9.11）：只记工具名与参数摘要，绝不记 api_key。</summary>
    private async Task WriteToolAuditAsync(
        CapabilityContext context,
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var summary = arguments.ToJsonString();
            if (summary.Length > 500)
            {
                summary = summary[..500] + "…";
            }

            var detail = $"工具 {toolName}；参数：{summary}";

            // 工具调用审计是业务写，走 SDK RPC（表上已无直接写权限）。
            var data = context.Data ?? throw new BusinessException(
                "当前请求没有业务数据会话，无法写审计。",
                ErrorCodes.BusinessError);

            await AuditService.WriteAsync(
                data,
                context.User.UserId,
                context.User.Username,
                "AI_TOOL_CALL",
                detail,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写工具调用审计失败");
        }
    }

    private static JsonObject ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(arguments) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>是否像「写操作」请求：含写词且不含读词。</summary>
    private static bool LooksLikeWriteIntent(string message)
    {
        var hasWrite = WriteKeywords.Any(k => message.Contains(k, StringComparison.Ordinal));
        var hasRead = ReadKeywords.Any(k => message.Contains(k, StringComparison.Ordinal));
        return hasWrite && !hasRead;
    }

    private static bool LooksLikeWriteTool(string toolName)
    {
        var name = toolName.ToLowerInvariant();
        return WriteKeywords.Any(k => name.Contains(k.ToLowerInvariant(), StringComparison.Ordinal))
            || new[] { "create", "update", "delete", "insert", "submit", "approve", "reject", "save", "remove", "edit", "new" }
                .Any(k => name.Contains(k, StringComparison.Ordinal));
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var cut = text[..maxLength];
        // 避免把代理对（emoji 等）截断成半个字符
        if (char.IsHighSurrogate(cut[^1]))
        {
            cut = cut[..^1];
        }

        return cut;
    }

    private static string ToText(object? value) => value switch
    {
        null => string.Empty,
        DBNull => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static double ToNumber(object? value)
    {
        TryToNumber(value, out var number);
        return number;
    }

    private static bool TryToNumber(object? value, out double number)
    {
        number = 0d;
        switch (value)
        {
            case null or DBNull:
                return false;
            case int i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            case short s:
                number = s;
                return true;
            case decimal d:
                number = (double)d;
                return true;
            case double db:
                number = db;
                return true;
            case float f:
                number = f;
                return true;
            case bool:
                return false;
            case string text:
                return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out number);
            default:
                return false;
        }
    }

    /// <summary>数据库值 → JSON 节点（前端只认 JSON 形状）。</summary>
    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        DBNull => null,
        JsonNode node => node.DeepClone(),
        JsonDocument document => JsonNode.Parse(document.RootElement.GetRawText()),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        short s => JsonValue.Create((int)s),
        decimal d => JsonValue.Create(d),
        double db => JsonValue.Create(db),
        float f => JsonValue.Create((double)f),
        DateTime dt => JsonValue.Create(dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
        DateTimeOffset dto => JsonValue.Create(dto.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
        Guid guid => JsonValue.Create(guid.ToString()),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        TimeSpan span => JsonValue.Create(span.ToString()),
        IDictionary<string, object?> map => ToJsonObject(map),
        IEnumerable<object?> list => ToJsonArray(list),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static JsonObject ToJsonObject(IDictionary<string, object?> map)
    {
        var result = new JsonObject();
        foreach (var pair in map)
        {
            result[pair.Key] = ToJsonNode(pair.Value);
        }

        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable<object?> list)
    {
        var result = new JsonArray();
        foreach (var item in list)
        {
            result.Add(ToJsonNode(item));
        }

        return result;
    }

    private sealed record ToolOutcome(bool Ok, string Summary, string Content, ChatEvent? Render)
    {
        public static ToolOutcome Failure(string summary, string content)
            => new(false, summary, content, ChatEvent.Render("text", new JsonObject { ["text"] = content }));
    }
}
