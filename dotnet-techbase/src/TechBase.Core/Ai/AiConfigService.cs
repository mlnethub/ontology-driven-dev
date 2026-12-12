using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TechBase.Data;
using TechBase.Data.Models;
using TechBase.Shared;

namespace TechBase.Core.Ai;

/// <summary>
/// 大模型配置服务：ai_config 表优先，AiOptions 兜底。
/// 读走 PostgREST（typed model + 过滤器，RLS 按租户过滤），写走 SQL 函数 + RPC
/// （techbase.fn_ai_config_upsert，见 migrations/006）。
/// 明文密钥只在进程内使用，接口层只回掩码。
/// </summary>
public sealed class AiConfigService : IAiConfigService, IAiSettingsProvider
{
    private readonly OpenAiClient _client;
    private readonly AiOptions _options;
    private readonly ILogger<AiConfigService> _logger;

    public AiConfigService(
        OpenAiClient client,
        IOptions<AiOptions> options,
        ILogger<AiConfigService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>取当前租户的 AI 配置；没有记录时回落到 AiOptions。</summary>
    public async Task<AiSettings> ResolveAsync(TenantData data, CancellationToken cancellationToken = default)
    {
        var rows = await data.Table<AiConfigRow>()
            .Select("base_url,api_key,model_id,max_tokens,enabled")
            .Limit(1)
            .Get(cancellationToken)
            .ConfigureAwait(false);

        var row = rows.Models.FirstOrDefault();
        if (row is null)
        {
            return new AiSettings(
                _options.BaseUrl,
                _options.ApiKey,
                _options.ModelId,
                _options.MaxTokens,
                _options.Enabled);
        }

        var baseUrl = string.IsNullOrWhiteSpace(row.ApiBaseUrl) ? _options.BaseUrl : row.ApiBaseUrl;
        var apiKey = string.IsNullOrWhiteSpace(row.ApiKey) ? _options.ApiKey : row.ApiKey;
        var modelId = string.IsNullOrWhiteSpace(row.ModelId) ? _options.ModelId : row.ModelId;
        var maxTokens = row.MaxTokens > 0 ? row.MaxTokens : _options.MaxTokens;

        return new AiSettings(baseUrl, apiKey, modelId, maxTokens, row.Enabled);
    }

    public async Task<AiConfigView> GetAsync(TenantData data, CancellationToken cancellationToken = default)
    {
        var settings = await ResolveAsync(data, cancellationToken).ConfigureAwait(false);
        return new AiConfigView(
            settings.BaseUrl,
            MaskApiKey(settings.ApiKey),
            settings.ModelId,
            settings.MaxTokens,
            settings.Enabled);
    }

    public async Task UpdateAsync(
        TenantData data,
        AiConfigUpdate input,
        long userId,
        CancellationToken cancellationToken = default)
    {
        var current = await ResolveAsync(data, cancellationToken).ConfigureAwait(false);

        var baseUrl = (input.BaseUrl ?? string.Empty).Trim();
        var modelId = (input.ModelId ?? string.Empty).Trim();
        // ApiKey 为 null / 空：保持原值不动
        var apiKey = string.IsNullOrWhiteSpace(input.ApiKey) ? current.ApiKey : input.ApiKey.Trim();
        var maxTokens = input.MaxTokens is > 0 ? input.MaxTokens.Value : current.MaxTokens;
        var enabled = !string.IsNullOrWhiteSpace(baseUrl)
            && !string.IsNullOrWhiteSpace(apiKey)
            && !string.IsNullOrWhiteSpace(modelId);

        await data.ExecuteAsync(
            "fn_ai_config_upsert",
            new Dictionary<string, object?>
            {
                ["p_base_url"] = baseUrl,
                ["p_api_key"] = apiKey,
                ["p_model_id"] = modelId,
                ["p_max_tokens"] = maxTokens,
                ["p_enabled"] = enabled,
                ["p_updated_by"] = userId,
            }).ConfigureAwait(false);
    }

    public async Task<AiTestResult> TestAsync(
        TenantData data,
        AiConfigUpdate? input,
        CancellationToken cancellationToken = default)
    {
        var current = await ResolveAsync(data, cancellationToken).ConfigureAwait(false);

        var baseUrl = (input?.BaseUrl ?? current.BaseUrl).Trim();
        var modelId = (input?.ModelId ?? current.ModelId).Trim();
        var apiKey = string.IsNullOrWhiteSpace(input?.ApiKey) ? current.ApiKey : input!.ApiKey!.Trim();

        if (string.IsNullOrWhiteSpace(baseUrl)
            || string.IsNullOrWhiteSpace(apiKey)
            || string.IsNullOrWhiteSpace(modelId))
        {
            return new AiTestResult(false, 0, null, "请先填写 Base URL、API Key 与模型 ID。");
        }

        var config = new AiModelConfig(baseUrl, apiKey, modelId, 32);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var reply = await _client.CompleteAsync(config, "请只回复两个字：正常", 32, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            return new AiTestResult(true, stopwatch.ElapsedMilliseconds, reply.Trim(), null);
        }
        catch (BusinessException ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "大模型连通性测试失败");
            return new AiTestResult(false, stopwatch.ElapsedMilliseconds, null, ex.Message);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "大模型连通性测试失败");
            return new AiTestResult(false, stopwatch.ElapsedMilliseconds, null, $"大模型连通性测试失败：{ex.Message}");
        }
    }

    /// <summary>密钥掩码：只保留头尾，绝不回明文；长度不足时全打星。</summary>
    public static string MaskApiKey(string? apiKey)
    {
        if (string.IsNullOrEmpty(apiKey))
        {
            return string.Empty;
        }

        if (apiKey.Length <= 7)
        {
            return new string('*', apiKey.Length);
        }

        return string.Concat(apiKey.AsSpan(0, 3), new string('*', apiKey.Length - 7), apiKey.AsSpan(apiKey.Length - 4));
    }
}
