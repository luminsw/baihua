using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Baihua.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary>
/// 图生图提示词英译。
///
/// FLUX.1 Kontext 的文本编码器（T5-XXL）对中文基本无响应：中文提示词等于"无指令"，
/// 模型会把参考图原样重建（实机 2026-12-01 确认：中文提示词输出与原图一致，英文提示词能正确改图）。
///
/// 翻译策略（都不阻塞生成）：① 已配置的线上 AI 提供商（不占显存，优先）；
/// ② 本机 OVMS 文本模型（qwen3 系列需在消息末尾加 <c>/no_think</c>，否则 content 为空）；
/// ③ 都失败返回 null，调用方用原文提交并告警。
/// </summary>
public sealed class ComfyStudioPromptTranslator
{
    private const string SystemPrompt =
        "You translate image-editing instructions into concise, natural English. " +
        "Output only the English instruction, without quotes or explanations.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _factory;
    private readonly ILogger<ComfyStudioPromptTranslator> _logger;
    private readonly ComfyStudioOptions _options;
    private readonly IAiConfigService? _aiConfig;

    public ComfyStudioPromptTranslator(
        IHttpClientFactory factory,
        ILogger<ComfyStudioPromptTranslator> logger,
        IOptions<ComfyStudioOptions> options,
        IAiConfigService? aiConfig = null)
    {
        _factory = factory;
        _logger = logger;
        _options = options.Value;
        _aiConfig = aiConfig;
    }

    /// <summary>翻译成英文；失败返回 null（调用方回退原文）。</summary>
    public async Task<string?> TranslateAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // 线上免费模型（deepseek-flash）偶发返回半截译文（实测 "Group photo," / "…, big"），
        // 半截指令约等于无指令，模型会把参考图原样重建。这里最多试 3 次取最完整的一版。
        string? best = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var candidate = await TryProviderAsync(text, ct);
            if (string.IsNullOrWhiteSpace(candidate)) break;
            if (IsCompleteTranslation(text, candidate)) return candidate;
            if (best == null || candidate.Length > best.Length) best = candidate;
        }
        if (best != null) return best;

        var ovms = await TryOvmsAsync(text, ct);
        if (!string.IsNullOrWhiteSpace(ovms)) return ovms;

        return null;
    }

    /// <summary>
    /// 译文完整性启发式：中文原句含多个分句（逗号/顿号）时，译文至少应保留相当比例的内容。
    /// 只判断"明显过短"（如 "Group photo,"），不误伤本来就简短的正常翻译。
    /// </summary>
    internal static bool IsCompleteTranslation(string source, string translated)
    {
        var clauses = source.Count(c => c is '，' or '、' or '；' or '。' or ',');
        if (clauses < 2) return true;
        // 多分句原句：译文应是完整句子（以 . ! ? 结尾）；半截（"Group photo," / "…, big"）判为不完整
        var trimmed = translated.TrimEnd();
        return trimmed.Length >= 30 && (trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?'));
    }

    /// <summary>① 线上 AI 提供商（OpenAI 兼容）：不占显存，优先使用。</summary>
    private async Task<string?> TryProviderAsync(string text, CancellationToken ct)
    {
        if (_aiConfig == null)
        {
            _logger.LogInformation("提示词英译：未注入 IAiConfigService，跳过线上 AI");
            return null;
        }

        try
        {
            var provider = _aiConfig.GetMainProvider();
            var model = provider?.Models.FirstOrDefault(m => m.IsMain)?.Name
                        ?? provider?.Models.FirstOrDefault()?.Name;
            var key = provider == null ? "" : _aiConfig.GetApiKey(provider.Id);
            _logger.LogInformation("提示词英译预检: provider={Provider} baseUrl={Base} model={Model} hasKey={HasKey}",
                provider?.Id ?? "(none)", provider?.AiBaseUrl ?? "", model ?? "", !string.IsNullOrWhiteSpace(key));

            if (provider == null || string.IsNullOrWhiteSpace(provider.AiBaseUrl)) return null;
            if (string.IsNullOrWhiteSpace(model)) return null;
            if (string.IsNullOrWhiteSpace(key)) return null;

            using var client = _factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(_options.PromptTranslateTimeoutSeconds, 5, 120));
            using var request = new HttpRequestMessage(HttpMethod.Post,
                provider.AiBaseUrl.TrimEnd('/') + "/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model,
                    messages = new[]
                    {
                        new { role = "system", content = SystemPrompt },
                        new { role = "user", content = text }
                    },
                    temperature = 0.2,
                    max_tokens = 256
                }, options: Json)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var resp = await client.SendAsync(request, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("提示词英译（{Provider}）返回 {Status}：{Body}",
                    provider.Id, (int)resp.StatusCode, Truncate(body, 200));
                return null;
            }

            return ExtractContent(body);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "提示词英译（线上 AI）失败，尝试本机 OVMS");
            return null;
        }
    }

    /// <summary>② 本机 OVMS 文本模型。</summary>
    private async Task<string?> TryOvmsAsync(string text, CancellationToken ct)
    {
        try
        {
            using var client = _factory.CreateClient();
            client.BaseAddress = new Uri(_options.OvmsUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(_options.PromptTranslateTimeoutSeconds, 5, 120));
            using var resp = await client.PostAsJsonAsync("/v1/chat/completions", new
            {
                model = _options.PromptTranslateModel,
                messages = new[]
                {
                    new { role = "system", content = SystemPrompt },
                    // Qwen3 是推理模型：不加 /no_think 会把 token 全花在思考上、content 为空（实测 16s 且空返回）
                    new { role = "user", content = text + " /no_think" }
                },
                temperature = 0.2,
                max_tokens = 128
            }, Json, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("提示词英译（OVMS）返回 {Status}：{Body}", (int)resp.StatusCode, Truncate(body, 200));
                return null;
            }

            return ExtractContent(body);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "提示词英译（OVMS）失败，改用原文提交");
            return null;
        }
    }

    private static string? ExtractContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return null;
            if (!choices[0].TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object) return null;
            if (!message.TryGetProperty("content", out var content)) return null;

            var value = content.GetString()?.Trim().Trim('"', '“', '”');
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
