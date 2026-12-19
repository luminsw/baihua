using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Baihua.Contracts.Ai;
using Baihua.Contracts.Capability;
using Baihua.Contracts.Assistant;
using Baihua.Contracts.Budget;
using Baihua.Contracts.Stock;
using Baihua.Contracts.Todo;
using Microsoft.Extensions.Localization;
using Baihua.Contracts.Anki;
using Baihua.Contracts.Achievements;
using Baihua.Contracts.Benchmark;
using Baihua.Contracts.Health;
using Baihua.Contracts.LocalModels;
using Baihua.Contracts.Metrics;
using Baihua.Contracts.OpenClaw;
using Baihua.Contracts.Scene;
using Baihua.Contracts.Master;
using Baihua.Contracts.Onboarding;
using Baihua.Contracts.Generate;

namespace Baihua.Web.Services
{
    public partial class ApiService {
        public async Task<AiGatewayDiagnosticsDto> GetAiGatewayDiagnosticsAsync(
            CancellationToken cancellationToken = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(QuickCallTimeout);
            var response = await _aiHttpClient.GetAsync("/api/ai/config/diagnostics", timeout.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<AiGatewayDiagnosticsDto>(timeout.Token)
                   ?? throw new InvalidOperationException("AI gateway diagnostics response was empty.");
        }

        public async Task<CapabilityInfo> GetCapabilityInfoAsync(CancellationToken cancellationToken = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(QuickCallTimeout);
            var response = await _httpClient.GetAsync("/api/capability", timeout.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<CapabilityInfo>(timeout.Token)
                   ?? throw new InvalidOperationException("Capability response was empty.");
        }

        // AI 配置管理 API
        public async Task<List<AiConfigProvider>> GetAiConfigProvidersAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync("/api/ai/config/providers", quick.Token);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<List<AiConfigProvider>>(quick.Token);
                if (result != null)
                {
                    List<LocalModelRegistryDto>? registry = null;
                    foreach (var provider in result)
                    {
                        var toolId = GetToolIdFromProviderUrl(provider.BaseUrl);
                        if (toolId != null)
                        {
                            try
                            {
                                registry ??= await GetLocalModelRegistryAsync(quick.Token);
                                var modelIds = registry
                                    .Where(r => r.Tool.Equals(toolId, StringComparison.OrdinalIgnoreCase))
                                    .Select(r => r.ModelId)
                                    .ToList();
                                MergeModels(provider.Models, modelIds);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "从注册表获取本地模型列表失败，ProviderId: {ProviderId}", provider.Id);
                            }
                        }
                    }
                }
                return result ?? new List<AiConfigProvider>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 AI 配置列表失败");
                return new List<AiConfigProvider>();
            }
        }

        public async Task<AiConfigProvider?> GetAiConfigProviderAsync(string providerId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync($"/api/ai/config/providers/{Uri.EscapeDataString(providerId)}", quick.Token);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return null;
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<AiConfigProvider>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 AI 配置详情失败，ProviderId: {ProviderId}", providerId);
                return null;
            }
        }

        public async Task<SaveAiProviderResult> SaveAiConfigProviderAsync(SaveAiProviderRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var json = JsonSerializer.Serialize(request);
                var httpContent = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _aiHttpClient.PostAsync("/api/ai/config/providers", httpContent, quick.Token);
                
                if (response.IsSuccessStatusCode)
                {
                    return new SaveAiProviderResult { Success = true, Message = _loc["Api_SaveSuccess"] };
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync();
                    return new SaveAiProviderResult 
                    { 
                        Success = false, 
                        Message = _loc["Api_SaveFailedWithError", error!]
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存 AI 配置失败，ProviderId: {ProviderId}", request.Id);
                return new SaveAiProviderResult
                {
                    Success = false,
                    Message = _loc["Api_SaveFailedWithError", ex.Message]
                };
            }
        }

        public async Task<bool> DeleteAiConfigProviderAsync(string providerId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.DeleteAsync($"/api/ai/config/providers/{Uri.EscapeDataString(providerId)}", quick.Token);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "删除 AI 配置失败，ProviderId: {ProviderId}", providerId);
                return false;
            }
        }

        public async Task<List<string>?> GetRemoteModelsAsync(string providerId)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var response = await _aiHttpClient.GetAsync(
                    $"/api/ai/config/providers/{Uri.EscapeDataString(providerId)}/remote-models", cts.Token);
                if (!response.IsSuccessStatusCode)
                    return null;
                var json = await response.Content.ReadAsStringAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("models", out var modelsArr))
                {
                    var result = new List<string>();
                    foreach (var item in modelsArr.EnumerateArray())
                    {
                        var id = item.GetString();
                        if (!string.IsNullOrEmpty(id))
                            result.Add(id);
                    }
                    return result;
                }
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "查询远程模型列表失败，ProviderId: {ProviderId}", providerId);
                return null;
            }
        }

        public async Task<EnvConfigHelp?> GetAiEnvConfigHelpAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync("/api/ai/config/env-help", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<EnvConfigHelp>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取环境变量配置帮助失败");
                return null;
            }
        }

        public async Task<List<AiProviderPreset>> GetAiProviderPresetsAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync("/api/ai/config/presets", quick.Token);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<List<AiProviderPreset>>(quick.Token);
                return result ?? new List<AiProviderPreset>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 AI 提供商预设失败");
                return new List<AiProviderPreset>();
            }
        }

        public async Task<AiCategoryConfigDto> GetAiCategoryConfigAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync("/api/ai/config/categories", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<AiCategoryConfigDto>(quick.Token)
                       ?? new AiCategoryConfigDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取任务分类模型配置失败");
                return new AiCategoryConfigDto();
            }
        }

        public async Task<bool> SaveAiCategoryConfigAsync(List<AiCategoryAssignmentDto> assignments)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.PutAsync("/api/ai/config/categories",
                    JsonContent.Create(new SaveAiCategoriesRequest { Assignments = assignments ?? new List<AiCategoryAssignmentDto>() }),
                    quick.Token);
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存任务分类模型配置失败");
                return false;
            }
        }

        public async Task<EmbeddingConfigDto> GetEmbeddingConfigAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.GetAsync("/api/embedding/config", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<EmbeddingConfigDto>(quick.Token) ?? new EmbeddingConfigDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 Embedding 配置失败");
                return new EmbeddingConfigDto();
            }
        }

        public async Task<SaveAiProviderResult> SaveEmbeddingConfigAsync(SaveEmbeddingConfigRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _aiHttpClient.PostAsync("/api/embedding/config", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<SaveAiProviderResult>(quick.Token)
                       ?? new SaveAiProviderResult { Success = false, Message = _loc["Api_UnknownError"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存 Embedding 配置失败");
                return new SaveAiProviderResult { Success = false, Message = ex.Message };
            }
        }

        public async Task<DailyCardResultDto> GetDailyCardAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/anki/daily?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<DailyCardResultDto>(quick.Token) ?? new DailyCardResultDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取每日卡片失败");
                return new DailyCardResultDto { HasCard = false, Message = _loc["Api_FetchFailed"] };
            }
        }

        public async Task<(bool Success, DailyProgressDto? Progress)> SubmitDailyAnswerAsync(string vaultId, string cardId, string result)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var request = new DailyAnswerRequestDto { CardId = cardId, Result = result };
                var response = await PostWithMetricsAsync($"/api/anki/daily/answer?vaultId={Uri.EscapeDataString(vaultId)}", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadFromJsonAsync<JsonElement>(quick.Token);
                var success = json.GetProperty("success").GetBoolean();
                var progress = json.TryGetProperty("progress", out var p) ? JsonSerializer.Deserialize<DailyProgressDto>(p.GetRawText(), _caseInsensitiveJsonOptions) : null;
                return (success, progress);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "提交每日卡片答案失败");
                return (false, null);
            }
        }

        public async Task<DailyProgressDto> GetDailyProgressAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/anki/daily/progress?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<DailyProgressDto>(quick.Token) ?? new DailyProgressDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取每日进度失败");
                return new DailyProgressDto();
            }
        }

        public async Task<bool> SaveCustomCardAsync(string vaultId, CustomCardRequestDto request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync($"/api/anki/custom-card?vaultId={Uri.EscapeDataString(vaultId)}", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存自定义卡片失败");
                return false;
            }
        }

        public async Task<int> GetAnkiCardCountAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/anki/card-count?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                var count = await response.Content.ReadFromJsonAsync<int>(quick.Token);
                return count;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取卡片数量失败");
                return 0;
            }
        }

        public async Task<BatchGenerateResultDto?> GenerateAnkiCardsBatchAsync(string vaultId, string directory, bool recursive = true)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var request = new BatchGenerateRequestDto { Directory = directory, Recursive = recursive };
                var response = await PostWithMetricsAsync($"/api/anki/generate-batch?vaultId={Uri.EscapeDataString(vaultId)}", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<BatchGenerateResultDto>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "批量生成记忆卡片失败");
                return null;
            }
        }

        public async Task<int> GetVaultCardCountAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/anki/vault-card-count?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<int>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取知识库卡片数量失败");
                return 0;
            }
        }

        public async Task<int> GetVaultNoteCountAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _vaultHttpClient.GetAsync($"/vault/note-count?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<int>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取知识库笔记数量失败");
                return 0;
            }
        }

        public async Task<AnkiSearchResult> SearchAnkiCardsAsync(string? query, string? vaultId, int limit = 100)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = $"/api/anki/search?limit={limit}";
                if (!string.IsNullOrWhiteSpace(query))
                    url += $"&q={Uri.EscapeDataString(query)}";
                if (!string.IsNullOrWhiteSpace(vaultId))
                    url += $"&vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<AnkiSearchResult>(quick.Token) ?? new AnkiSearchResult { Cards = new() };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "搜索 Anki 卡片失败");
                return new AnkiSearchResult { Cards = new() };
            }
        }

        public async Task<DeckListResult> GetAnkiDecksAsync(string? vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/anki/decks";
                if (!string.IsNullOrWhiteSpace(vaultId))
                    url += $"?vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<DeckListResult>(quick.Token) ?? new DeckListResult { Decks = new() };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 Anki 牌组失败");
                return new DeckListResult { Decks = new() };
            }
        }

        public async Task<GenerateCardsTaskDto?> GenerateAllCardsAsync(string vaultId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/anki/generate-all-ai?vaultId={Uri.EscapeDataString(vaultId)}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<GenerateCardsTaskDto>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "为知识库生成全部记忆卡片失败");
                return null;
            }
        }

        public async Task<List<LearnerDto>> GetLearnersAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync("/api/achievements/learners", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<LearnerDto>>(quick.Token) ?? new List<LearnerDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取学习者失败");
                return new List<LearnerDto>();
            }
        }

        public async Task<LearnerDto> CreateLearnerAsync(CreateLearnerRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync("/api/achievements/learners", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<LearnerDto>(quick.Token) ?? new LearnerDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建学习者失败");
                return new LearnerDto();
            }
        }

        public async Task<bool> SetDefaultLearnerAsync(int id)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync($"/api/achievements/learners/{id}/default", null, quick.Token);
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "设置默认学习者失败");
                return false;
            }
        }

        public async Task<bool> DeleteLearnerAsync(int id)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await _httpClient.DeleteAsync($"/api/achievements/learners/{id}", quick.Token);
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "删除学习者失败");
                return false;
            }
        }

        public async Task<List<AchievementDto>> GetAchievementsAsync(int learnerId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync($"/api/achievements?learnerId={learnerId}", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AchievementDto>>(quick.Token) ?? new List<AchievementDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取成就失败");
                return new List<AchievementDto>();
            }
        }

        public async Task<List<AchievementDto>> CheckAchievementsAsync(int learnerId)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync($"/api/achievements/check?learnerId={learnerId}", null, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AchievementDto>>(quick.Token) ?? new List<AchievementDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "检查成就失败");
                return new List<AchievementDto>();
            }
        }

        // ===== FAM-31 家庭奖励 =====

        public async Task<List<RewardProgressDto>> GetRewardProgressAsync(string? vaultId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/rewards/progress";
                if (!string.IsNullOrEmpty(vaultId))
                    url += $"?vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<RewardProgressDto>>(quick.Token) ?? new List<RewardProgressDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取奖励进度失败");
                return new List<RewardProgressDto>();
            }
        }

        public async Task<RewardConfigDto> CreateRewardAsync(CreateRewardRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync("/api/rewards", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<RewardConfigDto>(quick.Token) ?? new RewardConfigDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建奖励失败");
                return new RewardConfigDto();
            }
        }

        public async Task<List<RewardClaimDto>> TriggerRewardsAsync(string? vaultId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/rewards/trigger";
                if (!string.IsNullOrEmpty(vaultId))
                    url += $"?vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await PostWithMetricsAsync(url, null, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<RewardClaimDto>>(quick.Token) ?? new List<RewardClaimDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "触发奖励检查失败");
                return new List<RewardClaimDto>();
            }
        }

        // ===== FAM-30 亲子互考 =====

        public async Task<QuizSessionDto> CreateQuizAsync(CreateQuizRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync("/api/quiz/create", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<QuizSessionDto>(quick.Token) ?? new QuizSessionDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建互考失败");
                throw;
            }
        }

        public async Task<QuizResultDto> SubmitQuizAnswerAsync(SubmitAnswerRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync("/api/quiz/answer", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<QuizResultDto>(quick.Token) ?? new QuizResultDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "提交互考答案失败");
                throw;
            }
        }

        // ===== 多行业选择题题库学习（/learn）=====

        public async Task<List<Baihua.Contracts.Learn.QuizBankOverviewDto>> GetLearnBanksAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                quick.CancelAfter(QuickCallTimeout);
                var response = await GetWithMetricsAsync("/api/learn/banks", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<Baihua.Contracts.Learn.QuizBankOverviewDto>>(quick.Token)
                       ?? new List<Baihua.Contracts.Learn.QuizBankOverviewDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取题库列表失败");
                return new List<Baihua.Contracts.Learn.QuizBankOverviewDto>();
            }
        }

        public async Task<List<Baihua.Contracts.Learn.QuizQuestionViewDto>> DrawLearnQuestionsAsync(string bankCode, int count = 10, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            var response = await GetWithMetricsAsync($"/api/learn/banks/{Uri.EscapeDataString(bankCode)}/questions?count={count}", quick.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<List<Baihua.Contracts.Learn.QuizQuestionViewDto>>(quick.Token)
                   ?? new List<Baihua.Contracts.Learn.QuizQuestionViewDto>();
        }

        public async Task<Baihua.Contracts.Learn.QuizAnswerResultDto?> SubmitLearnAnswerAsync(string bankCode, Baihua.Contracts.Learn.QuizAnswerSubmitDto submit, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            var response = await PostWithMetricsAsync(
                $"/api/learn/banks/{Uri.EscapeDataString(bankCode)}/answer", JsonContent.Create(submit), quick.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizAnswerResultDto>(quick.Token);
        }

        /// <summary>AI 生成题库预览（不落库；30 题分批可能耗时数分钟，用 15 分钟超时客户端）</summary>
        public async Task<Baihua.Contracts.Learn.QuizGeneratePreviewDto> GenerateLearnPreviewAsync(
            Baihua.Contracts.Learn.QuizGenerateRequestDto request, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                var response = await PostWithMetricsAsync(
                    "/api/learn/generate/preview", JsonContent.Create(request), linked.Token, _aiLongHttpClient);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(linked.Token);
                    return new Baihua.Contracts.Learn.QuizGeneratePreviewDto
                    {
                        Success = false,
                        Error = $"生成失败（HTTP {(int)response.StatusCode}）：{body}",
                    };
                }
                return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizGeneratePreviewDto>(
                           cancellationToken: linked.Token)
                       ?? new Baihua.Contracts.Learn.QuizGeneratePreviewDto { Success = false, Error = "后端返回空结果" };
            }
            catch (OperationCanceledException)
            {
                return new Baihua.Contracts.Learn.QuizGeneratePreviewDto { Success = false, Error = "生成超时或已取消" };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AI 生成题库预览失败");
                return new Baihua.Contracts.Learn.QuizGeneratePreviewDto { Success = false, Error = $"生成失败：{ex.Message}" };
            }
        }

        /// <summary>题库统计（整体 + 各家庭成员）：总题数、已刷、掌握、待复习、正确率</summary>
        public async Task<Baihua.Contracts.Learn.QuizBankStatsBundleDto?> GetLearnBankStatsAsync(
            string bankCode, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await GetWithMetricsAsync(
                    $"/api/learn/banks/{Uri.EscapeDataString(bankCode)}/stats", quick.Token);
                if (!response.IsSuccessStatusCode) return null;
                return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizBankStatsBundleDto>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取题库统计失败：{BankCode}", bankCode);
                return null;
            }
        }

        /// <summary>创建后台生成任务（立即返回 jobId；页面关闭后任务继续）</summary>
        public async Task<string?> CreateLearnGenerateJobAsync(
            Baihua.Contracts.Learn.QuizGenerateRequestDto request, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await PostWithMetricsAsync("/api/learn/generate/jobs", JsonContent.Create(request), quick.Token);
                if (!response.IsSuccessStatusCode) return null;
                var created = await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizGenerateJobCreatedDto>(quick.Token);
                return string.IsNullOrWhiteSpace(created?.JobId) ? null : created.JobId;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建题库生成后台任务失败");
                return null;
            }
        }

        /// <summary>查询后台生成任务状态与结果</summary>
        public async Task<Baihua.Contracts.Learn.QuizGenerateJobDto?> GetLearnGenerateJobAsync(
            string jobId, CancellationToken cancellationToken = default)
        {
            // 任务详情包含完整题库包（可能上百 KB）：用长超时客户端 + 失败重试，
            // 避免偶发的连接取消导致「完成后无法自动打开结果」。
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var started = DateTime.UtcNow;
                using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                quick.CancelAfter(LongHttpTimeout);
                try
                {
                    var response = await GetWithMetricsAsync(
                        $"/api/learn/generate/jobs/{Uri.EscapeDataString(jobId)}", quick.Token, _longHttpClient);
                    if (!response.IsSuccessStatusCode) return null;
                    return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizGenerateJobDto>(quick.Token);
                }
                catch (Exception ex)
                {
                    var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;
                    _logger.LogWarning(ex, "查询题库生成任务失败（第 {Attempt} 次，{ElapsedMs}ms）：{JobId}",
                        attempt, elapsed, jobId);
                    if (attempt >= 3 || cancellationToken.IsCancellationRequested) return null;
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
            }
            return null;
        }

        /// <summary>最近的后台生成任务</summary>
        public async Task<List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>> ListLearnGenerateJobsAsync(
            int limit = 10, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await GetWithMetricsAsync($"/api/learn/generate/jobs?limit={Math.Clamp(limit, 1, 50)}", quick.Token);
                if (!response.IsSuccessStatusCode) return new List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>();
                return await response.Content.ReadFromJsonAsync<List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>>(quick.Token)
                       ?? new List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取题库生成任务列表失败");
                return new List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>();
            }
        }

        /// <summary>取消后台生成任务</summary>
        public async Task<bool> CancelLearnGenerateJobAsync(string jobId, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await PostWithMetricsAsync(
                    $"/api/learn/generate/jobs/{Uri.EscapeDataString(jobId)}/cancel", null, quick.Token);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "取消题库生成任务失败：{JobId}", jobId);
                return false;
            }
        }

        /// <summary>行业画像列表（生成页行业/题型下拉）</summary>
        public async Task<List<Baihua.Contracts.Learn.QuizIndustryProfileDto>> GetLearnIndustryProfilesAsync(
            CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await GetWithMetricsAsync("/api/learn/industries", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<Baihua.Contracts.Learn.QuizIndustryProfileDto>>(quick.Token)
                       ?? new List<Baihua.Contracts.Learn.QuizIndustryProfileDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取行业画像失败");
                return new List<Baihua.Contracts.Learn.QuizIndustryProfileDto>();
            }
        }

        /// <summary>校验题库包（粘贴模式 / 删除题目后复检），不落库</summary>
        public async Task<Baihua.Contracts.Learn.QuizBankValidationResultDto?> ValidateLearnPackageAsync(
            Baihua.Contracts.Learn.QuizBankPackage package, CancellationToken cancellationToken = default)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quick.CancelAfter(QuickCallTimeout);
            try
            {
                var response = await PostWithMetricsAsync("/api/learn/validate", JsonContent.Create(package), quick.Token);
                if (!response.IsSuccessStatusCode) return null;
                return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizBankValidationResultDto>(quick.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "校验题库包失败");
                return null;
            }
        }

        /// <summary>导入题库包（默认 append，不覆盖已存在条目/题目）</summary>
        public async Task<Baihua.Contracts.Learn.QuizBankImportResultDto?> ImportLearnPackageAsync(
            Baihua.Contracts.Learn.QuizBankPackage package, bool overwriteExisting = false,
            CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(LongHttpTimeout);
            try
            {
                var payload = new Baihua.Contracts.Learn.QuizBankImportRequestDto
                {
                    Package = package,
                    OverwriteExisting = overwriteExisting,
                };
                var response = await PostWithMetricsAsync(
                    "/api/learn/import", JsonContent.Create(payload), linked.Token, _longHttpClient);
                if (!response.IsSuccessStatusCode) return null;
                return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizBankImportResultDto>(
                    cancellationToken: linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "导入题库包失败");
                return null;
            }
        }

        /// <summary>删除题库（连条目/题目/答题记录；不可撤销）</summary>
        public async Task<Baihua.Contracts.Learn.QuizBankDeleteResultDto?> DeleteLearnBankAsync(
            string bankCode, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(LongHttpTimeout);
            try
            {
                var response = await DeleteWithMetricsAsync(
                    $"/api/learn/banks/{Uri.EscapeDataString(bankCode)}", linked.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("删除题库失败：{BankCode} HTTP {Status}", bankCode, (int)response.StatusCode);
                    return null;
                }
                return await response.Content.ReadFromJsonAsync<Baihua.Contracts.Learn.QuizBankDeleteResultDto>(
                    cancellationToken: linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "删除题库失败：{BankCode}", bankCode);
                return null;
            }
        }

        /// <summary>
        /// 取题库包导出文件（供 WebUI 的 /api/learn/banks/{code}/export 端点回给浏览器）。
        /// 返回文件名 + 原始字节；题库不存在或后端不可用返回 null。
        /// </summary>
        public async Task<(string FileName, byte[] Content)?> ExportLearnBankPackageAsync(
            string bankCode, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(LongHttpTimeout);
            try
            {
                var response = await GetWithMetricsAsync(
                    $"/api/learn/banks/{Uri.EscapeDataString(bankCode)}/export", linked.Token, _longHttpClient);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("导出题库失败：{BankCode} HTTP {Status}", bankCode, (int)response.StatusCode);
                    return null;
                }

                var content = await response.Content.ReadAsByteArrayAsync(linked.Token);
                var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                    ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                    ?? $"quizbank-{bankCode}.json";
                return (fileName, content);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "导出题库失败：{BankCode}", bankCode);
                return null;
            }
        }

        public async Task<List<LeaderboardEntryDto>> GetLeaderboardAsync(string type, string? vaultId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = $"/api/achievements/leaderboard/{type}";
                if (!string.IsNullOrEmpty(vaultId))
                    url += $"?vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<LeaderboardEntryDto>>(quick.Token) ?? new List<LeaderboardEntryDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取赛舟榜失败");
                return new List<LeaderboardEntryDto>();
            }
        }

        public async Task<DashboardDataDto> GetDashboardAsync(string? vaultId = null, int? learnerId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/achievements/dashboard";
                var query = new List<string>();
                if (!string.IsNullOrEmpty(vaultId))
                    query.Add($"vaultId={Uri.EscapeDataString(vaultId)}");
                if (learnerId.HasValue)
                    query.Add($"learnerId={learnerId.Value}");
                if (query.Count > 0)
                    url += "?" + string.Join("&", query);
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<DashboardDataDto>(quick.Token) ?? new DashboardDataDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取家长看板失败");
                return new DashboardDataDto();
            }
        }

        public async Task<CheckinDataDto> GetCheckinDataAsync(string? vaultId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/checkin";
                if (!string.IsNullOrEmpty(vaultId))
                    url += $"?vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<CheckinDataDto>(quick.Token) ?? new CheckinDataDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取学习打卡数据失败");
                return new CheckinDataDto();
            }
        }

        public async Task<CheckinMakeupResultDto> MakeupCheckinAsync(CheckinMakeupRequest request)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await PostWithMetricsAsync("/api/checkin/makeup", JsonContent.Create(request), quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<CheckinMakeupResultDto>(quick.Token) ?? new CheckinMakeupResultDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "补签失败");
                return new CheckinMakeupResultDto { Success = false, Message = "补签失败" };
            }
        }

        public async Task<WeeklyCompareResultDto> GetWeeklyCompareAsync(string? vaultId = null, int? learnerId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = "/api/achievements/leaderboard/compare";
                var query = new List<string>();
                if (!string.IsNullOrEmpty(vaultId)) query.Add($"vaultId={Uri.EscapeDataString(vaultId)}");
                if (learnerId.HasValue) query.Add($"learnerId={learnerId.Value}");
                if (query.Count > 0) url += "?" + string.Join("&", query);
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<WeeklyCompareResultDto>(quick.Token) ?? new WeeklyCompareResultDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取和自己比数据失败");
                return new WeeklyCompareResultDto();
            }
        }

        public async Task<List<LeaderboardEntryDto>> GetRoleLeaderboardAsync(string role, string? vaultId = null)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var url = $"/api/achievements/leaderboard/role?role={Uri.EscapeDataString(role)}";
                if (!string.IsNullOrEmpty(vaultId)) url += $"&vaultId={Uri.EscapeDataString(vaultId)}";
                var response = await GetWithMetricsAsync(url, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<LeaderboardEntryDto>>(quick.Token) ?? new List<LeaderboardEntryDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取角色排行榜失败");
                return new List<LeaderboardEntryDto>();
            }
        }

        public async Task<LeaderboardSettingsDto> GetAllFamilyTabSettingAsync()
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var response = await GetWithMetricsAsync("/api/achievements/leaderboard/settings/all-family-tab", quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<LeaderboardSettingsDto>(quick.Token) ?? new LeaderboardSettingsDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取全家排行设置失败");
                return new LeaderboardSettingsDto();
            }
        }

        public async Task<LeaderboardSettingsDto> SetAllFamilyTabSettingAsync(bool enabled)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                var body = JsonSerializer.Serialize(new LeaderboardSettingsDto { AllFamilyTabEnabled = enabled });
                var content = new StringContent(body, Encoding.UTF8, "application/json");
                var response = await PostWithMetricsAsync("/api/achievements/leaderboard/settings/all-family-tab", content, quick.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<LeaderboardSettingsDto>(quick.Token) ?? new LeaderboardSettingsDto();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "设置全家排行失败");
                return new LeaderboardSettingsDto();
            }
        }

        public async Task<PlatformInfoResponse?> GetPlatformAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithMetricsAsync("/api/health/os", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<PlatformInfoResponse>(linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取平台信息失败");
                return null;
            }
        }

        // 请求指标统计 API
        public async Task<MetricsSummary?> GetMetricsSummaryAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithFallbackAsync("/api/metrics/summary", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<MetricsSummary>(linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取请求指标摘要失败");
                return null;
            }
        }

        public async Task<List<RequestMetric>> GetSlowestRequestsAsync(int count = 10, CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithFallbackAsync($"/api/metrics/slowest?count={count}", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<RequestMetric>>(linked.Token) ?? new List<RequestMetric>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取慢请求列表失败");
                return new List<RequestMetric>();
            }
        }

        public async Task<List<PathFrequency>> GetFrequentPathsAsync(int count = 10, CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithFallbackAsync($"/api/metrics/frequent?count={count}", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<PathFrequency>>(linked.Token) ?? new List<PathFrequency>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取高频请求路径失败");
                return new List<PathFrequency>();
            }
        }

        public async Task<List<RequestMetric>> GetRecentErrorsAsync(int count = 10, CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithFallbackAsync($"/api/metrics/errors?count={count}", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<RequestMetric>>(linked.Token) ?? new List<RequestMetric>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取最近错误请求失败");
                return new List<RequestMetric>();
            }
        }

        public async Task<bool> ClearMetricsAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await _httpClient.PostAsync("/api/metrics/clear", null, linked.Token);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "清空请求指标失败");
                return false;
            }
        }

        #region 本地模型注册表


        public async Task<List<LocalModelRegistryDto>> GetLocalModelRegistryAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                var response = await GetWithMetricsAsync("/api/local-models/registry", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<LocalModelRegistryDto>>(linked.Token) ?? new List<LocalModelRegistryDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取本地模型注册表失败");
                return new List<LocalModelRegistryDto>();
            }
        }


        public async Task<List<LocalRuntimeStatusDto>> GetLocalRuntimeStatusAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                using var response = await _httpClient.GetAsync("/api/local-models/runtime", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<LocalRuntimeStatusDto>>(linked.Token) ?? new List<LocalRuntimeStatusDto>();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "获取本地推理服务状态失败");
                return new List<LocalRuntimeStatusDto>();
            }
        }

        public async Task<LocalRuntimeActionDto> LocalRuntimeActionAsync(string id, string action, CancellationToken cancellationToken = default)
        {
            // 启动接口最多等 2.5 秒即返回（后台继续跑 bh start），普通 30s 超时足够
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
            using var response = await _httpClient.PostAsync($"/api/local-models/runtime/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(action)}", null, linked.Token);
            var body = await response.Content.ReadAsStringAsync(linked.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(ExtractError(body, response.StatusCode));
            return await response.Content.ReadFromJsonAsync<LocalRuntimeActionDto>(linked.Token)
                   ?? new LocalRuntimeActionDto { Ok = false, Message = "接口返回为空" };
        }

        public async Task<LocalRuntimeSettingsDto?> GetLocalRuntimeSettingsAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var quick = new CancellationTokenSource(QuickCallTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
                using var response = await _httpClient.GetAsync("/api/local-models/runtime/settings", linked.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<LocalRuntimeSettingsDto>(linked.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "读取本地推理按需启动设置失败");
                return null;
            }
        }

        public async Task<LocalRuntimeSettingsDto> SaveLocalRuntimeAutoStartAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
            using var response = await _httpClient.PostAsJsonAsync("/api/local-models/runtime/settings",
                new LocalRuntimeSettingsDto { AutoStart = enabled }, linked.Token);
            var body = await response.Content.ReadAsStringAsync(linked.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(ExtractError(body, response.StatusCode));
            return await response.Content.ReadFromJsonAsync<LocalRuntimeSettingsDto>(linked.Token)
                   ?? new LocalRuntimeSettingsDto { AutoStart = enabled };
        }


        #endregion



        #region AI 调用性能指标

        public async Task<AiMetricsSummaryDto?> GetAiMetricsSummaryAsync(int days = 7, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _aiHttpClient.GetAsync($"/api/ai/metrics/summary?days={days}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<AiMetricsSummaryDto>(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 AI 指标总览失败");
                return null;
            }
        }

        public async Task<List<AiProviderMetricsDto>> GetAiProviderMetricsAsync(int days = 7, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _aiHttpClient.GetAsync($"/api/ai/metrics/providers?days={days}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AiProviderMetricsDto>>(cancellationToken) ?? new List<AiProviderMetricsDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 Provider 指标失败");
                return new List<AiProviderMetricsDto>();
            }
        }

        public async Task<List<AiModelMetricsDto>> GetAiModelMetricsAsync(int days = 7, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _aiHttpClient.GetAsync($"/api/ai/metrics/models?days={days}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AiModelMetricsDto>>(cancellationToken) ?? new List<AiModelMetricsDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取模型指标失败");
                return new List<AiModelMetricsDto>();
            }
        }

        public async Task<List<AiMetricsTrendDto>> GetAiMetricsTrendsAsync(int days = 7, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _aiHttpClient.GetAsync($"/api/ai/metrics/trends?days={days}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AiMetricsTrendDto>>(cancellationToken) ?? new List<AiMetricsTrendDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 AI 指标趋势失败");
                return new List<AiMetricsTrendDto>();
            }
        }

        public async Task<List<AiUsageMetricDto>> GetAiRecentMetricsAsync(int limit = 50, int days = 7, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _aiHttpClient.GetAsync($"/api/ai/metrics/recent?limit={limit}&days={days}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<List<AiUsageMetricDto>>(cancellationToken) ?? new List<AiUsageMetricDto>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取最近 AI 调用记录失败");
                return new List<AiUsageMetricDto>();
            }
        }

        public async Task SetSceneAsync(Baihua.Contracts.Scene.AppScene scene, CancellationToken cancellationToken = default)
        {
            var payload = new { scene = (int)scene };
            var response = await _httpClient.PostAsJsonAsync("/api/scene", payload, cancellationToken);
            response.EnsureSuccessStatusCode();
        }

        #endregion

        #region 虚拟师父

        public async Task<CreateMasterResponse> CreateMasterAsync(string goal, string industry, CancellationToken cancellationToken = default)
        {
            var payload = new { goal, industry };
            var response = await _httpClient.PostAsJsonAsync("/api/master/create", payload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? _loc["Api_MasterCreateFailed", (int)response.StatusCode]);
            }
            return await response.Content.ReadFromJsonAsync<CreateMasterResponse>(cancellationToken)
                   ?? new CreateMasterResponse { Success = false, Message = _loc["Api_CreateFailed"] };
        }

        private static async Task<string?> TryGetErrorMessageAsync(HttpResponseMessage response)
        {
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body)) return null;

                using var doc = JsonDocument.Parse(body);
                // Try both PascalCase and camelCase (server uses PascalCase, some endpoints use camelCase)
                foreach (var key in new[] { "Message", "message", "Title", "title", "error", "Error" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                        return val.GetString();
                }
            }
            catch { }
            return null;
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamMasterChatAsync(
            string masterId,
            string message,
            string stage,
            List<(bool IsUser, string Content)>? history = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var payload = new Dictionary<string, object?>
            {
                ["masterId"] = masterId,
                ["message"] = message,
                ["stage"] = stage
            };
            if (history != null && history.Count > 0)
                payload["history"] = history.Select(h => new { role = h.IsUser ? "user" : "assistant", content = h.Content }).ToList();

            var json = JsonSerializer.Serialize(payload);
            var httpContent = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "/api/master/chat/stream") { Content = httpContent },
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? _loc["Api_MasterChatFailed", (int)response.StatusCode]);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? currentEvent = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line == null) break;

                if (line.StartsWith("event: "))
                {
                    currentEvent = line.Substring(7).Trim();
                }
                else if (line.StartsWith("data: "))
                {
                    var data = line.Substring(6);
                    if (currentEvent == "delta")
                    {
                        var text = TryExtractContent(data);
                        if (!string.IsNullOrEmpty(text))
                        {
                            yield return new ChatStreamEvent { Type = "delta", Content = text };
                        }
                    }
                    else if (currentEvent == "done")
                    {
                        yield return new ChatStreamEvent { Type = "done" };
                        yield break;
                    }
                    else if (currentEvent == "error")
                    {
                        throw new InvalidOperationException(_loc["Api_MasterChatError", data!]);
                    }
                }
                else if (string.IsNullOrEmpty(line))
                {
                    currentEvent = null;
                }
            }
        }

        public async Task<StageCompleteResponse> MasterStageCompleteAsync(string masterId, string stageName, CancellationToken cancellationToken = default)
        {
            var payload = new { stageName };
            var response = await _httpClient.PostAsJsonAsync($"/api/master/{masterId}/stage-complete", payload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? _loc["Api_StageCompleteFailed", (int)response.StatusCode]);
            }
            return await response.Content.ReadFromJsonAsync<StageCompleteResponse>(cancellationToken)
                   ?? new StageCompleteResponse { Success = false, Message = _loc["Api_OperationFailed"] };
        }

        public async Task<ApprenticeProfileResponse> GetMasterProfileAsync(string masterId, CancellationToken cancellationToken = default)
        {
            var response = await _httpClient.GetAsync($"/api/master/{masterId}/profile", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? _loc["Api_ProfileFetchFailed", (int)response.StatusCode]);
            }
            return await response.Content.ReadFromJsonAsync<ApprenticeProfileResponse>(cancellationToken)
                   ?? new ApprenticeProfileResponse { Success = false, Message = _loc["Api_FetchFailed"] };
        }

        public async Task<AssessResponse> MasterAssessAsync(string masterId, string type = "capability", CancellationToken cancellationToken = default)
        {
            var payload = new { type };
            var response = await _httpClient.PostAsJsonAsync($"/api/master/{masterId}/assess", payload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? _loc["Api_AssessFailedWithHttp", (int)response.StatusCode]);
            }
            return await response.Content.ReadFromJsonAsync<AssessResponse>(cancellationToken)
                   ?? new AssessResponse { Success = false, Message = _loc["Api_AssessFailed"] };
        }

        public async Task<List<MasterListItem>> GetMastersAsync(CancellationToken cancellationToken = default)
        {
            var response = await _httpClient.GetAsync("/api/master", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await TryGetErrorMessageAsync(response);
                throw new HttpRequestException(error ?? $"获取师父列表失败 (HTTP {(int)response.StatusCode})");
            }
            return await response.Content.ReadFromJsonAsync<List<MasterListItem>>(cancellationToken)
                   ?? new List<MasterListItem>();
        }

        public async Task<bool> DeleteMasterAsync(string masterId, CancellationToken cancellationToken = default)
        {
            var response = await _httpClient.DeleteAsync($"/api/master/{masterId}", cancellationToken);
            return response.IsSuccessStatusCode;
        }

        public async Task<MasterEvictResponse> EvictMasterAsync(string masterId, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _httpClient.PostAsync($"/api/master/{masterId}/evict", null, cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<MasterEvictResponse>(cancellationToken)
                    ?? new MasterEvictResponse { Success = false, Message = _loc["Api_CleanupFailed"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "清理师父数据失败，MasterId: {MasterId}", masterId);
                return new MasterEvictResponse { Success = false, Message = _loc["Api_CleanupFailedWithError", ex.Message] };
            }
        }

        public async Task<ApprenticeProfileResponse> UpdateMasterProfileAsync(string masterId, UpdateProfileRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                var json = JsonSerializer.Serialize(request);
                var httpContent = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _httpClient.PutAsync($"/api/master/{masterId}/profile", httpContent, cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<ApprenticeProfileResponse>(cancellationToken)
                    ?? new ApprenticeProfileResponse { Success = false, Message = _loc["Api_UpdateFailed"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "更新师父画像失败，MasterId: {MasterId}", masterId);
                return new ApprenticeProfileResponse { Success = false, Message = _loc["Api_UpdateFailedWithError", ex.Message] };
            }
        }

        public async Task<VaultFocusListResponse> GetVaultFocusAsync(string masterId, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _httpClient.GetAsync($"/api/master/{masterId}/vault-focus", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<VaultFocusListResponse>(cancellationToken)
                    ?? new VaultFocusListResponse { Success = false, Message = _loc["Api_FetchFailed"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取知识库关联失败，MasterId: {MasterId}", masterId);
                return new VaultFocusListResponse { Success = false, Message = _loc["Api_FetchFailedWithError", ex.Message] };
            }
        }

        public async Task<VaultFocusUpdateResponse> UpdateVaultFocusAsync(string masterId, VaultFocusUpdateRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                var json = JsonSerializer.Serialize(request);
                var httpContent = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync($"/api/master/{masterId}/vault-focus", httpContent, cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<VaultFocusUpdateResponse>(cancellationToken)
                    ?? new VaultFocusUpdateResponse { Success = false, Message = _loc["Api_OperationFailed"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "更新知识库关联失败，MasterId: {MasterId}", masterId);
                return new VaultFocusUpdateResponse { Success = false, Message = $"操作失败：{ex.Message}" };
            }
        }

        public async Task<VaultFocusUpdateResponse> RemoveVaultFocusAsync(string masterId, string vaultId, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _httpClient.DeleteAsync($"/api/master/{masterId}/vault-focus/{vaultId}", cancellationToken);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<VaultFocusUpdateResponse>(cancellationToken)
                    ?? new VaultFocusUpdateResponse { Success = false, Message = _loc["Api_OperationFailed"] };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "取消知识库关联失败，MasterId: {MasterId}", masterId);
                return new VaultFocusUpdateResponse { Success = false, Message = $"操作失败：{ex.Message}" };
            }
        }

        // ============ AI 绘图（ComfyUI） ============


        private static async Task<ComfyGenerateResultDto> ReadComfyGenerateResultAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string? error = null;
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == System.Text.Json.JsonValueKind.String)
                        error = err.GetString();
                }
                catch { }
                throw new InvalidOperationException(error ?? $"HTTP {(int)response.StatusCode}");
            }
            return System.Text.Json.JsonSerializer.Deserialize<ComfyGenerateResultDto>(body, _caseInsensitiveJsonOptions)
                ?? throw new InvalidOperationException("空响应");
        }

        #endregion
    }

    public class GenerateCardsTaskDto
    {
        public bool Success { get; set; }
        public string TaskId { get; set; } = "";
        public string Message { get; set; } = "";
        public string VaultName { get; set; } = "";
    }

    public class ComfyStatusDto
    {
        public bool Available { get; set; }
    }

    public class ComfyGenerateResultDto
    {
        public int Id { get; set; }
        public string Url { get; set; } = "";
        public double DurationSeconds { get; set; }
    }

    public class ComfyHistoryItemDto
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "";
        public string Prompt { get; set; } = "";
        public string Url { get; set; } = "";
        public bool IsSuccess { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
