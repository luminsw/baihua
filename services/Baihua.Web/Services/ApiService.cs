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
using Baihua.Contracts.CompanyAccounting;
using Baihua.Contracts.ComputePool;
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
using Baihua.Contracts.Medical;
using Baihua.Contracts.Draw;
using Baihua.Contracts.Uplink;

namespace Baihua.Web.Services
{
    /// <summary>
    /// AI 流式响应事件
    /// </summary>
    public class ChatStreamEvent
    {
        public string Type { get; set; } = "";
        public string? Content { get; set; }
        public string? ToolName { get; set; }
        public Dictionary<string, object?>? ToolArguments { get; set; }
    }

    public interface IApiService : IBaihuaHealthApi
    {
        /// <summary>快速健康检查，后台不可用时抛出异常（3秒超时）</summary>
        Task CheckHealthFastAsync(CancellationToken cancellationToken = default);
        Task<HealthFixResultDto> FixHealthIssuesAsync(CancellationToken cancellationToken = default);
        Task<JsonElement> SetupOpenClawAsync(CancellationToken cancellationToken = default);

        Task<List<TaskInfo>> GetTasksAsync();
        Task<TaskInfo?> GetTaskAsync(string taskId);
        Task<OnboardingStatusDto> GetOnboardingStatusAsync();
        Task<bool> CompleteOnboardingAsync();
        Task<VaultGenerationResponse> CreateVaultGenerationTaskAsync(string industry, string keyword, string? model = null, int noteCount = 30, bool generateCards = false, string? detailLevel = null);
        // 家庭病历本（成员档案 / 病历记录 / AI 诊断）
        Task<List<MedicalMemberDto>> GetMedicalMembersAsync(CancellationToken cancellationToken = default);
        Task<MedicalMemberDetailDto?> GetMedicalMemberDetailAsync(int id, CancellationToken cancellationToken = default);
        Task<MedicalMemberDto> CreateMedicalMemberAsync(CreateMedicalMemberRequest request, CancellationToken cancellationToken = default);
        Task<MedicalMemberDto?> UpdateMedicalMemberAsync(int id, UpdateMedicalMemberRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteMedicalMemberAsync(int id, CancellationToken cancellationToken = default);
        Task<MedicalRecordDto> CreateMedicalRecordAsync(int memberId, CreateMedicalRecordRequest request, CancellationToken cancellationToken = default);
        Task<MedicalRecordDto?> UpdateMedicalRecordAsync(int id, UpdateMedicalRecordRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteMedicalRecordAsync(int id, CancellationToken cancellationToken = default);
        Task<AiDiagnoseResultDto> RunAiDiagnosisAsync(AiDiagnoseRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteAiDiagnosisAsync(int id, CancellationToken cancellationToken = default);

        Task<List<AiProviderInfo>> GetAiProvidersAsync();


        Task<StockRecommendationResponse> GetStockRecommendationsAsync(string? strategy = null, string? industry = null, string? horizon = null, string? prompt = null, string? direction = null, bool refresh = false, CancellationToken cancellationToken = default);
        Task<List<string>> GetStockIndustriesAsync(CancellationToken cancellationToken = default);
        Task<TopicSuggestionResponse> GetTopicSuggestionsAsync(string? context = null, bool refresh = false, CancellationToken cancellationToken = default);
        Task<StockEvaluationResponse> EvaluateStockAsync(string code, bool refresh = false, CancellationToken cancellationToken = default);

        // 股票账本（持仓）：规则计算，不依赖 AI
        Task<StockPortfolioResponse> GetStockPortfolioAsync(CancellationToken cancellationToken = default);
        Task<List<string>> GetStockAccountsAsync(CancellationToken cancellationToken = default);
        Task<List<StockCashDto>> GetStockCashesAsync(CancellationToken cancellationToken = default);
        Task<StockMutationResult> SetStockCashAsync(StockCashRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> RecordStockDividendAsync(StockDividendRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> RecordStockBonusAsync(StockBonusRequest request, CancellationToken cancellationToken = default);
        Task<StockCapitalFlowPageDto> GetStockCapitalFlowsAsync(StockCapitalFlowQuery? query = null, CancellationToken cancellationToken = default);
        Task<StockMutationResult> RecordStockCapitalFlowAsync(StockCapitalFlowRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> DeleteStockCapitalFlowAsync(int id, CancellationToken cancellationToken = default);
        Task<StockSnapshotSeriesDto> GetStockSnapshotsAsync(int days = 180, CancellationToken cancellationToken = default);
        Task<StockMutationResult> TakeStockSnapshotAsync(CancellationToken cancellationToken = default);
        Task<StockSnapshotBackfillResult> BackfillStockSnapshotAsync(StockSnapshotBackfillRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> TransferStockCapitalAsync(StockCapitalTransferRequest request, CancellationToken cancellationToken = default);
        Task<StockPerformanceDto> GetStockPerformanceAsync(CancellationToken cancellationToken = default);
        Task<StockRuleReviewDto> GetStockRuleReviewAsync(int days = 60, CancellationToken cancellationToken = default);
        Task<StockAiReviewDto> GetStockAiReviewAsync(int days = 90, CancellationToken cancellationToken = default);

        /// <summary>策略回测：历史日 K 重演规则，输出逐规则证据与净值对比</summary>
        Task<StockBacktestResultDto> GetStockBacktestAsync(int days = 365, string? codes = null, CancellationToken cancellationToken = default);

        /// <summary>影子模拟盘：虚拟组合总览（含实时行情与规则结论）</summary>
        Task<StockShadowPortfolioDto> GetStockShadowPortfolioAsync(CancellationToken cancellationToken = default);
        Task<StockShadowResult> RecordStockShadowTradeAsync(StockShadowTradeRequest request, CancellationToken cancellationToken = default);
        Task<StockShadowResult> TakeStockShadowSnapshotAsync(CancellationToken cancellationToken = default);
        Task<List<StockShadowSnapshotDto>> GetStockShadowNavAsync(CancellationToken cancellationToken = default);
        Task<List<StockShadowTradeDto>> GetStockShadowTradesAsync(CancellationToken cancellationToken = default);
        Task<StockShadowConfigDto> GetStockShadowConfigAsync(CancellationToken cancellationToken = default);
        Task<StockShadowResult> UpdateStockShadowConfigAsync(StockShadowConfigDto request, CancellationToken cancellationToken = default);

        /// <summary>买入交易计划：入场区间 / 建议股数 / 止损位 / 风险敞口</summary>
        Task<StockTradePlanResponse> GetStockTradePlansAsync(IEnumerable<string> codes, decimal maxPositionPct = 0m, CancellationToken cancellationToken = default);
        Task<StockRuleTuningDto> GetStockRuleTuningAsync(int days = 180, string? thresholds = null, int minHoldings = 0, CancellationToken cancellationToken = default);
        Task<StockDiagnosticsDto> GetStockDiagnosticsAsync(CancellationToken cancellationToken = default);
        Task<StockReconciliationDto> GetStockReconciliationAsync(CancellationToken cancellationToken = default);
        Task<StockPnlAttributionDto> GetStockPnlAttributionAsync(CancellationToken cancellationToken = default);

        /// <summary>估值分位：一批代码的 PE/PB/PS 当期值与 5 年 / 3 年分位（「贵不贵」面板）</summary>
        Task<StockValuationResponse> GetStockValuationsAsync(IEnumerable<string> codes, CancellationToken cancellationToken = default);
        /// <summary>导出账本（原始字节，前端走 blob 下载）；传 sinceUtc 得到增量档（只能 merge 恢复）</summary>
        Task<StockLedgerDownload> DownloadStockLedgerAsync(DateTime? sinceUtc = null, CancellationToken cancellationToken = default);
        Task<StockLedgerRestoreResult> RestoreStockLedgerAsync(StockLedgerRestoreRequest request, CancellationToken cancellationToken = default);
        Task<StockBackupResultDto> CreateStockBackupAsync(CancellationToken cancellationToken = default);
        Task<StockBackupListDto> GetStockBackupsAsync(CancellationToken cancellationToken = default);
        Task<StockTradeReplayDto> GetStockTradeReplayAsync(int days = 120, decimal threshold = 0.40m, string? windowAnchor = null, CancellationToken cancellationToken = default);
        Task<StockTradeImportResult> ImportStockTradesAsync(StockTradeImportRequest request, CancellationToken cancellationToken = default);
        /// <summary>投资政策单：本金 / 期限 / 可承受回撤 → 股债现金目标比例</summary>
        Task<StockAllocationPolicyDto> GetStockAllocationAsync(CancellationToken cancellationToken = default);

        /// <summary>保存投资政策单（校验失败时 Success=false，Message 里有原因）</summary>
        Task<StockAllocationSaveResult> SaveStockAllocationAsync(StockAllocationSaveRequest request, CancellationToken cancellationToken = default);

        /// <summary>规则阈值（库里的覆盖项 + 代码默认；CustomRules 标出改过哪几项）</summary>
        Task<StockRuleSettingsDto> GetStockRuleSettingsAsync(CancellationToken cancellationToken = default);

        /// <summary>采纳某一档阈值 / 恢复默认（Rule=all 全部恢复；校验失败时 Success=false）</summary>
        Task<StockRuleThresholdUpdateResult> SaveStockRuleThresholdAsync(StockRuleThresholdUpdateRequest request, CancellationToken cancellationToken = default);

        Task<StockFeeSettings> GetStockFeesAsync(CancellationToken cancellationToken = default);
        Task<StockFeeSettings> SaveStockFeesAsync(StockFeeSettings settings, CancellationToken cancellationToken = default);
        Task<StockFeeSettings> ResetStockFeesAsync(CancellationToken cancellationToken = default);
        Task<StockTradePageDto> GetStockTradesAsync(StockTradeQuery? query = null, CancellationToken cancellationToken = default);
        Task<StockMutationResult> AddStockHoldingAsync(StockHoldingRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> UpdateStockHoldingAsync(int id, StockHoldingRequest request, CancellationToken cancellationToken = default);
        Task<StockMutationResult> DeleteStockHoldingAsync(int id, CancellationToken cancellationToken = default);
        Task<StockMutationResult> SellStockAsync(StockSellRequest request, CancellationToken cancellationToken = default);
        Task<StockImportResult> ImportStockHoldingsAsync(StockImportRequest request, CancellationToken cancellationToken = default);
        Task<List<BudgetTransaction>> GetBudgetTransactionsAsync(int? year = null, int? month = null, CancellationToken cancellationToken = default);
        Task<BudgetTransaction> AddBudgetTransactionAsync(BudgetCreateRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteBudgetTransactionAsync(Guid id, CancellationToken cancellationToken = default);
        Task<BudgetSummary> GetBudgetSummaryAsync(int? year = null, int? month = null, CancellationToken cancellationToken = default);

        // 个人待办清单
        Task<List<TodoItemDto>> GetTodosAsync(CancellationToken cancellationToken = default);
        Task<TodoItemDto> AddTodoAsync(CreateTodoRequest request, CancellationToken cancellationToken = default);
        Task<TodoItemDto?> UpdateTodoAsync(int id, UpdateTodoRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteTodoAsync(int id, CancellationToken cancellationToken = default);
        Task<List<TodoGoalDto>> GetTodoGoalsAsync(CancellationToken cancellationToken = default);
        Task<AiTodoPreviewDto> GenerateTodosAsync(GenerateTodosRequest request, CancellationToken cancellationToken = default);
        Task<TodoGoalDto> SaveGeneratedTodosAsync(SaveGeneratedTodosRequest request, CancellationToken cancellationToken = default);
        Task<bool> DeleteTodoGoalAsync(int id, CancellationToken cancellationToken = default);


        Task<string> GetGlobalDetailLevelAsync(CancellationToken cancellationToken = default);
        Task SetGlobalDetailLevelAsync(string level, CancellationToken cancellationToken = default);
        Task<SearchResponse> SearchAsync(string query, string vaultId);
        Task<IndexStatusDto> GetIndexStatusAsync(string vaultId);
        Task<bool> RebuildIndexAsync(string vaultId, CancellationToken cancellationToken = default);
        Task<AiNoteResponse> AskAIAsync(string query, bool saveToVault);
        Task<AiTaskResponse> CreateAiTaskAsync(string query, bool saveToVault, string vaultId, string? model = null, bool autoSplit = false, string? systemPrompt = null, string? industry = null);
        Task<ChatResponse> ChatAsync(string message, CancellationToken cancellationToken = default);
        IAsyncEnumerable<string> StreamChatAsync(string message, string providerId, string model, List<(bool IsUser, string Content)>? history = null, CancellationToken cancellationToken = default);

        // 直接调用 Baihua.AI（纯 AI，无 RAG/记忆/Function Calling）
        Task<ChatResponse> ChatDirectAsync(string message, string? providerId = null, string? model = null, CancellationToken cancellationToken = default);

        // 本地视觉识别（Qwen2.5-VL + OpenVINO）
        Task<VisionStatusDto> GetVisionStatusAsync(CancellationToken cancellationToken = default);
        Task<VisionStatusDto> StartVisionServerAsync(CancellationToken cancellationToken = default);
        Task<VisionStatusDto> StopVisionServerAsync(CancellationToken cancellationToken = default);
        Task<VisionResultDto> RecognizeImageAsync(byte[] imageBytes, string prompt, string model, CancellationToken cancellationToken = default);


        string GetBackendBaseUrl();
        Task<bool> DeleteTaskAsync(string taskId);
        Task<bool> DeleteAllTasksAsync();
        Task<bool> CancelTaskAsync(string taskId);
        Task<AiTaskResponse> RetryAiTaskAsync(string taskId, int timeoutMinutes = 0, string? model = null);

        Task<VaultNoteResponse?> ReadVaultNoteAsync(string path, string vaultId);
        Task<bool> WriteVaultNoteAsync(string path, string content, string vaultId);
        Task<GenerateMissingNoteResponse?> GenerateMissingNoteAsync(string linkPath, string vaultId);
        Task<VaultBrowseResponse?> GetVaultBrowseAsync(string vaultId, string? path = null);
        Task<VaultNotesBatchResponse?> GetVaultNotesBatchAsync(string vaultId);

        Task<string?> GetVaultRootAsync();
        Task<bool> SetVaultRootAsync(string vaultPath);

        // AI 配置管理
        Task<List<AiConfigProvider>> GetAiConfigProvidersAsync();
        Task<AiGatewayDiagnosticsDto> GetAiGatewayDiagnosticsAsync(CancellationToken cancellationToken = default);
        Task<CapabilityInfo> GetCapabilityInfoAsync(CancellationToken cancellationToken = default);
        Task<AiConfigProvider?> GetAiConfigProviderAsync(string providerId);
        Task<SaveAiProviderResult> SaveAiConfigProviderAsync(SaveAiProviderRequest request);
        Task<bool> DeleteAiConfigProviderAsync(string providerId);
        Task<List<string>?> GetRemoteModelsAsync(string providerId);
        Task<EnvConfigHelp?> GetAiEnvConfigHelpAsync();
        Task<List<AiProviderPreset>> GetAiProviderPresetsAsync();
        Task<AiCategoryConfigDto> GetAiCategoryConfigAsync();
        Task<bool> SaveAiCategoryConfigAsync(List<AiCategoryAssignmentDto> assignments);

        // 算力池（局域网算力总览与选用）
        Task<ComputePoolViewDto?> GetComputePoolAsync();
        Task<bool> RefreshComputePoolAsync();

    /// <summary>一键把本机 OVMS 登记为本地算力提供方（Tier2）。</summary>
    Task<(bool ok, string message)> RegisterLocalOvmsAsync();
        Task<(bool ok, string? error)> SelectComputeModelAsync(string serverId, string modelName);
        Task<BenchmarkRunResultDto?> RunComputeBenchmarkAsync(string serverId, string modelName);
        Task<(bool ok, string? error)> PullComputeModelAsync(string serverId, string modelName);
        Task<(bool ok, string? message, string? error)> DeployComputeModelAsync(string serverId, string modelName);
        Task<(bool ok, string? text, string? error)> RunPoolChatAsync(string modelName, string prompt);
        Task<(bool ok, string? error)> DeleteComputePeerAsync(Guid peerId);

        // Embedding 配置
        Task<EmbeddingConfigDto> GetEmbeddingConfigAsync();
        Task<SaveAiProviderResult> SaveEmbeddingConfigAsync(SaveEmbeddingConfigRequest request);

        // 每日一帖 Anki
        Task<DailyCardResultDto> GetDailyCardAsync(string vaultId);
        Task<(bool Success, DailyProgressDto? Progress)> SubmitDailyAnswerAsync(string vaultId, string cardId, string result);
        Task<DailyProgressDto> GetDailyProgressAsync(string vaultId);
        Task<bool> SaveCustomCardAsync(string vaultId, CustomCardRequestDto request);
        Task<int> GetAnkiCardCountAsync(string vaultId);
        Task<BatchGenerateResultDto?> GenerateAnkiCardsBatchAsync(string vaultId, string directory, bool recursive = true);
        Task<int> GetVaultCardCountAsync(string vaultId);
        Task<int> GetVaultNoteCountAsync(string vaultId);
        Task<GenerateCardsTaskDto?> GenerateAllCardsAsync(string vaultId);
        Task<AnkiSearchResult> SearchAnkiCardsAsync(string? query, string? vaultId, int limit = 100);
        Task<DeckListResult> GetAnkiDecksAsync(string? vaultId);

        // 成就与赛舟榜
        Task<List<LearnerDto>> GetLearnersAsync();
        Task<LearnerDto> CreateLearnerAsync(CreateLearnerRequest request);
        Task<bool> SetDefaultLearnerAsync(int id);
        Task<bool> DeleteLearnerAsync(int id);
        Task<List<AchievementDto>> GetAchievementsAsync(int learnerId);
        Task<List<AchievementDto>> CheckAchievementsAsync(int learnerId);
        Task<List<RewardProgressDto>> GetRewardProgressAsync(string? vaultId = null);
        Task<RewardConfigDto> CreateRewardAsync(CreateRewardRequest request);
        Task<List<RewardClaimDto>> TriggerRewardsAsync(string? vaultId = null);
        Task<QuizSessionDto> CreateQuizAsync(CreateQuizRequest request);
        Task<QuizResultDto> SubmitQuizAnswerAsync(SubmitAnswerRequest request);

        // 多行业选择题题库学习（/learn）
        Task<List<Baihua.Contracts.Learn.QuizBankOverviewDto>> GetLearnBanksAsync(CancellationToken cancellationToken = default);
        Task<List<Baihua.Contracts.Learn.QuizQuestionViewDto>> DrawLearnQuestionsAsync(string bankCode, int count = 10, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizAnswerResultDto?> SubmitLearnAnswerAsync(string bankCode, Baihua.Contracts.Learn.QuizAnswerSubmitDto submit, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizGeneratePreviewDto> GenerateLearnPreviewAsync(Baihua.Contracts.Learn.QuizGenerateRequestDto request, CancellationToken cancellationToken = default);
        Task<string?> CreateLearnGenerateJobAsync(Baihua.Contracts.Learn.QuizGenerateRequestDto request, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizGenerateJobDto?> GetLearnGenerateJobAsync(string jobId, CancellationToken cancellationToken = default);
        Task<List<Baihua.Contracts.Learn.QuizGenerateJobSummaryDto>> ListLearnGenerateJobsAsync(int limit = 10, CancellationToken cancellationToken = default);
        Task<bool> CancelLearnGenerateJobAsync(string jobId, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizBankStatsBundleDto?> GetLearnBankStatsAsync(string bankCode, CancellationToken cancellationToken = default);
        Task<List<Baihua.Contracts.Learn.QuizIndustryProfileDto>> GetLearnIndustryProfilesAsync(CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizBankValidationResultDto?> ValidateLearnPackageAsync(Baihua.Contracts.Learn.QuizBankPackage package, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizBankImportResultDto?> ImportLearnPackageAsync(Baihua.Contracts.Learn.QuizBankPackage package, bool overwriteExisting = false, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Learn.QuizBankDeleteResultDto?> DeleteLearnBankAsync(string bankCode, CancellationToken cancellationToken = default);
        Task<(string FileName, byte[] Content)?> ExportLearnBankPackageAsync(string bankCode, CancellationToken cancellationToken = default);
        Task<List<LeaderboardEntryDto>> GetLeaderboardAsync(string type, string? vaultId = null);
        Task<DashboardDataDto> GetDashboardAsync(string? vaultId = null, int? learnerId = null);
        Task<CheckinDataDto> GetCheckinDataAsync(string? vaultId = null);
        Task<CheckinMakeupResultDto> MakeupCheckinAsync(CheckinMakeupRequest request);
        Task<WeeklyCompareResultDto> GetWeeklyCompareAsync(string? vaultId = null, int? learnerId = null);
        Task<List<LeaderboardEntryDto>> GetRoleLeaderboardAsync(string role, string? vaultId = null);
        Task<LeaderboardSettingsDto> GetAllFamilyTabSettingAsync();
        Task<LeaderboardSettingsDto> SetAllFamilyTabSettingAsync(bool enabled);

        // 平台信息
        Task<PlatformInfoResponse?> GetPlatformAsync(CancellationToken cancellationToken = default);

        // 本地模型部署


        Task<List<LocalModelRegistryDto>> GetLocalModelRegistryAsync(CancellationToken cancellationToken = default);
        Task<List<LocalRuntimeStatusDto>> GetLocalRuntimeStatusAsync(CancellationToken cancellationToken = default);
        Task<LocalRuntimeActionDto> LocalRuntimeActionAsync(string id, string action, CancellationToken cancellationToken = default);
        Task<LocalRuntimeSettingsDto?> GetLocalRuntimeSettingsAsync(CancellationToken cancellationToken = default);
        Task<LocalRuntimeSettingsDto> SaveLocalRuntimeAutoStartAsync(bool enabled, CancellationToken cancellationToken = default);


        // 请求指标统计
        Task<MetricsSummary?> GetMetricsSummaryAsync(CancellationToken cancellationToken = default);
        Task<List<RequestMetric>> GetSlowestRequestsAsync(int count = 10, CancellationToken cancellationToken = default);
        Task<List<PathFrequency>> GetFrequentPathsAsync(int count = 10, CancellationToken cancellationToken = default);
        Task<List<RequestMetric>> GetRecentErrorsAsync(int count = 10, CancellationToken cancellationToken = default);
        Task<bool> ClearMetricsAsync(CancellationToken cancellationToken = default);


        // AI 调用性能指标
        Task<AiMetricsSummaryDto?> GetAiMetricsSummaryAsync(int days = 7, CancellationToken cancellationToken = default);
        Task<List<AiProviderMetricsDto>> GetAiProviderMetricsAsync(int days = 7, CancellationToken cancellationToken = default);
        Task<List<AiModelMetricsDto>> GetAiModelMetricsAsync(int days = 7, CancellationToken cancellationToken = default);
        Task<List<AiMetricsTrendDto>> GetAiMetricsTrendsAsync(int days = 7, CancellationToken cancellationToken = default);
        Task<List<AiUsageMetricDto>> GetAiRecentMetricsAsync(int limit = 50, int days = 7, CancellationToken cancellationToken = default);

        // 场景管理
        Task SetSceneAsync(Baihua.Contracts.Scene.AppScene scene, CancellationToken cancellationToken = default);

        // 虚拟师父
        Task<CreateMasterResponse> CreateMasterAsync(string goal, string industry, CancellationToken cancellationToken = default);
        IAsyncEnumerable<ChatStreamEvent> StreamMasterChatAsync(string masterId, string message, string stage, List<(bool IsUser, string Content)>? history = null, CancellationToken cancellationToken = default);
        Task<StageCompleteResponse> MasterStageCompleteAsync(string masterId, string stageName, CancellationToken cancellationToken = default);
        Task<ApprenticeProfileResponse> GetMasterProfileAsync(string masterId, CancellationToken cancellationToken = default);
        Task<AssessResponse> MasterAssessAsync(string masterId, string type = "capability", CancellationToken cancellationToken = default);
        Task<List<MasterListItem>> GetMastersAsync(CancellationToken cancellationToken = default);
        Task<bool> DeleteMasterAsync(string masterId, CancellationToken cancellationToken = default);
        Task<MasterEvictResponse> EvictMasterAsync(string masterId, CancellationToken cancellationToken = default);
        Task<ApprenticeProfileResponse> UpdateMasterProfileAsync(string masterId, UpdateProfileRequest request, CancellationToken cancellationToken = default);
        Task<VaultFocusListResponse> GetVaultFocusAsync(string masterId, CancellationToken cancellationToken = default);
        Task<VaultFocusUpdateResponse> UpdateVaultFocusAsync(string masterId, VaultFocusUpdateRequest request, CancellationToken cancellationToken = default);
        Task<VaultFocusUpdateResponse> RemoveVaultFocusAsync(string masterId, string vaultId, CancellationToken cancellationToken = default);

        Task<byte[]?> SynthesizeSpeechAsync(string text, string voice, float speed = 1.0f, CancellationToken cancellationToken = default);
        Task<List<TtsVoice>?> GetTtsVoicesAsync(CancellationToken cancellationToken = default);

        // 生成工作室（六模态：文生图 / 图生图 / 文生视频 / 图生视频 / 图生文 / 视频生文）
        // 页面走 IApiService 注入（与其余页面一致）；contracts 见 Baihua.Contracts.Draw。
        Task<Baihua.Contracts.Draw.StudioStatusDto?> GetStudioStatusAsync(bool force = false, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Draw.StudioSubmitDto?> SubmitStudioJobAsync(Baihua.Contracts.Draw.StudioGenerateRequest request, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Draw.StudioTaskDto?> GetStudioTaskAsync(string id, CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Draw.StudioUploadDto?> UploadStudioImageAsync(byte[] bytes, string name, CancellationToken cancellationToken = default);
        Task<List<Baihua.Contracts.Draw.StudioGalleryItemDto>> GetStudioGalleryAsync(CancellationToken cancellationToken = default);
        Task<bool> DeleteStudioGalleryItemAsync(string id, CancellationToken cancellationToken = default);
        Task<bool> DeleteStudioUploadAsync(string id, CancellationToken cancellationToken = default);
        Task<(bool Ok, string Text, string Error)> TranslateStudioPromptAsync(string prompt, CancellationToken cancellationToken = default);
        Task<(bool Ok, string Message, string Path)> OpenStudioResultsFolderAsync(string? path = null, CancellationToken cancellationToken = default);
        Task<Dictionary<string, Baihua.Contracts.Draw.StudioPresetCapabilityDto>> GetStudioPresetsAsync(CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.Draw.StudioServiceActionDto?> StudioServiceActionAsync(string name, string action, CancellationToken cancellationToken = default);

        // AI 对话入口页（Open WebUI 可选容器组件）状态与启停
        Task<Baihua.Contracts.OpenWebUi.OpenWebUiRuntimeStatusDto?> GetOpenWebUiRuntimeStatusAsync(CancellationToken cancellationToken = default);
        Task<Baihua.Contracts.OpenWebUi.OpenWebUiRuntimeActionDto> OpenWebUiRuntimeActionAsync(string action, CancellationToken cancellationToken = default);

        /// <summary>
        /// 读取工作室媒体（upload/results）字节，供 WebUI 同源代理 /api/studio/{path} 使用。
        /// 返回 null 表示后端没有该文件（页面按缺图处理）。
        /// </summary>
        Task<(byte[] Bytes, string ContentType)?> GetStudioMediaAsync(string relativePath, CancellationToken cancellationToken = default);

        // 公司记账（一人公司）
        Task<CompanyBookResponse> GetCompanyBookAsync(CancellationToken cancellationToken = default);
        Task<CompanyBookDto> UpdateCompanyBookAsync(CompanyBookUpdateRequest request, CancellationToken cancellationToken = default);
        Task<List<CompanyBookDto>> GetCompanyBooksAsync(CancellationToken cancellationToken = default);
        Task<CompanyBookDto> CreateCompanyBookAsync(CompanyBookCreateRequest request, CancellationToken cancellationToken = default);
        Task<CompanyBookResponse> ActivateCompanyBookAsync(Guid id, CancellationToken cancellationToken = default);
        Task<List<CompanyAccountDto>> GetCompanyAccountsAsync(bool includeArchived = false, CancellationToken cancellationToken = default);
        Task<CompanyAccountDto> CreateCompanyAccountAsync(CompanyAccountRequest request, CancellationToken cancellationToken = default);
        Task<CompanyAccountDto> UpdateCompanyAccountAsync(Guid id, CompanyAccountRequest request, CancellationToken cancellationToken = default);
        Task DeleteCompanyAccountAsync(Guid id, CancellationToken cancellationToken = default);
        Task<List<CompanyTransactionDto>> GetCompanyTransactionsAsync(int? year = null, int? month = null, string? type = null, Guid? accountId = null, string? keyword = null, int? limit = null, CancellationToken cancellationToken = default);
        Task<CompanyTransactionDto> CreateCompanyTransactionAsync(CompanyTransactionRequest request, CancellationToken cancellationToken = default);
        Task<CompanyTransactionDto> UpdateCompanyTransactionAsync(Guid id, CompanyTransactionRequest request, CancellationToken cancellationToken = default);
        Task DeleteCompanyTransactionAsync(Guid id, CancellationToken cancellationToken = default);
        Task<CompanySummaryDto> GetCompanySummaryAsync(int? year = null, int? month = null, int? quarter = null, CancellationToken cancellationToken = default);
        Task<List<CompanyInvoiceDto>> GetCompanyInvoicesAsync(int? year = null, int? quarter = null, string? direction = null, string? status = null, string? keyword = null, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceDto> CreateCompanyInvoiceAsync(CompanyInvoiceRequest request, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceDto> UpdateCompanyInvoiceAsync(Guid id, CompanyInvoiceRequest request, CancellationToken cancellationToken = default);
        Task DeleteCompanyInvoiceAsync(Guid id, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceOcrResultDto> RecognizeCompanyInvoiceAsync(CompanyInvoiceOcrRequest request, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceDto> UploadCompanyInvoiceAttachmentAsync(Guid id, CompanyInvoiceAttachmentRequest request, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceAttachmentStream> OpenCompanyInvoiceAttachmentAsync(Guid id, string? range = null, CancellationToken cancellationToken = default);
        Task<string> GetCompanyInvoiceAttachmentTextAsync(Guid id, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceDto> DeleteCompanyInvoiceAttachmentAsync(Guid id, CancellationToken cancellationToken = default);
        Task<List<CompanyInvoiceTransactionSuggestionDto>> GetCompanyInvoiceTransactionSuggestionsAsync(Guid id, CancellationToken cancellationToken = default);
        Task<CompanyInvoiceConvertResultDto> ConvertCompanyInvoiceToTransactionAsync(Guid id, CompanyInvoiceConvertRequest request, CancellationToken cancellationToken = default);
        Task<CompanyPendingInvoicesDto> GetCompanyPendingInvoicesAsync(CancellationToken cancellationToken = default);
        Task<CompanyTaxEstimateDto> GetCompanyTaxEstimateAsync(int? year = null, int? quarter = null, CancellationToken cancellationToken = default);
        Task<CompanyTaxSettingDto> UpdateCompanyTaxSettingsAsync(CompanyTaxSettingUpdateRequest request, CancellationToken cancellationToken = default);
        Task<CompanyCsvDownload> DownloadCompanyTransactionsCsvAsync(int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default);
        Task<CompanyCsvDownload> DownloadCompanyInvoicesCsvAsync(int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default);
        Task<CompanyBankImportPreviewDto> PreviewCompanyBankImportAsync(CompanyBankImportPreviewRequest request, CancellationToken cancellationToken = default);
        Task<CompanyBankImportResultDto> CommitCompanyBankImportAsync(CompanyBankImportCommitRequest request, CancellationToken cancellationToken = default);
        Task<CompanyCategoryListDto> GetCompanyCategoriesAsync(CancellationToken cancellationToken = default);
        Task<CompanyCategoryDto> CreateCompanyCategoryAsync(CompanyCategoryRequest request, CancellationToken cancellationToken = default);
        Task DeleteCompanyCategoryAsync(Guid id, CancellationToken cancellationToken = default);

        // 百花 → 花阁 上行（管理员直传）
        Task<UplinkStatusDto?> GetUplinkStatusAsync();
        Task<(UplinkStatusDto? status, string? error)> PairUplinkAsync(UplinkPairRequestDto request);
        Task<(bool ok, string? error)> UnbindUplinkAsync();
        Task<List<UplinkVaultCandidateDto>> GetUplinkVaultsAsync();
        Task<(string? jobId, string? error)> StartUplinkTransferAsync(UplinkTransferRequestDto request);
        Task<UplinkTransferJobDto?> GetUplinkJobAsync(string jobId);
        Task<List<UplinkTransferJobDto>> GetUplinkJobsAsync();
        Task<(bool ok, string? error)> CancelUplinkTransferAsync(string jobId);
        Task<(string? jobId, string? error)> RetryUplinkTransferAsync(string jobId);
        Task<(UplinkConflictDetailDto? detail, string? error)> GetUplinkConflictAsync(string jobId, string path);
        Task<List<string>> GetUplinkIgnoredAsync(string vaultId);
        Task<(bool ok, string? error)> AddUplinkIgnoredAsync(string vaultId, string path);
        Task<(bool ok, string? error)> RemoveUplinkIgnoredAsync(string vaultId, string path);
    }


    public partial class ApiService : IApiService

    {
        /// <summary>任务列表、提供方、删除等；后台不可达时尽快失败，避免整页卡住。</summary>
        private static readonly TimeSpan QuickCallTimeout = TimeSpan.FromSeconds(15);

        /// <summary>拆笔记、AI 等长请求，仅用 HttpClient 全局超时。</summary>
        private static readonly TimeSpan LongHttpTimeout = TimeSpan.FromMinutes(5);
        private static readonly JsonSerializerOptions _caseInsensitiveJsonOptions = new() { PropertyNameCaseInsensitive = true };

        private readonly HttpClient _httpClient;
        private readonly HttpClient _longHttpClient;
        private readonly HttpClient _aiHttpClient;
        private readonly HttpClient _aiLongHttpClient;
        private readonly HttpClient _vaultHttpClient;
        private readonly SettingsService _settingsService;
        private readonly ILogger<ApiService> _logger;
        private readonly IStringLocalizer<Baihua.Web.Localization.SharedResources> _loc;
        private readonly ApiCallMetricsService? _metricsService;
        private readonly EndToEndPerformanceService? _e2eService;

        private readonly string _fallbackBaseUrl = "http://127.0.0.1:8788";

        public ApiService(IHttpClientFactory httpClientFactory, SettingsService settingsService, ILogger<ApiService> logger, IStringLocalizer<Baihua.Web.Localization.SharedResources> loc, IServiceProvider serviceProvider)
        {
            _settingsService = settingsService;
            _logger = logger;
            _loc = loc;
            _httpClient = httpClientFactory.CreateClient("FamilyApi");
            _longHttpClient = httpClientFactory.CreateClient("FamilyApiLong");
            _aiHttpClient = httpClientFactory.CreateClient("AiApi");
            _aiLongHttpClient = httpClientFactory.CreateClient("FamilyApiAiLong");
            _vaultHttpClient = httpClientFactory.CreateClient("VaultApi");
            
            // 延迟获取服务避免循环依赖
            _metricsService = serviceProvider.GetService<ApiCallMetricsService>();
            _e2eService = serviceProvider.GetService<EndToEndPerformanceService>();
            
            EnsurePrimaryBaseAddress();
        }
        
        public async Task<SystemHealthReportDto> GetFullHealthAsync(CancellationToken cancellationToken = default)
        {
            // 完整健康报告在后端有 25s 预算；这里加一个额外超时上限避免前端长时间等待。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            var response = await GetWithFallbackAsync("/api/health/full", linked.Token);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<SystemHealthReportDto>(linked.Token)
                   ?? new SystemHealthReportDto();
        }

        public async Task CheckHealthFastAsync(CancellationToken cancellationToken = default)
        {
            // 快速健康检查：3秒超时，后台不可用时抛出异常
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            var response = await GetWithFallbackAsync("/api/health/simple", linked.Token);
            response.EnsureSuccessStatusCode();
        }

        public async Task<HealthFixResultDto> FixHealthIssuesAsync(CancellationToken cancellationToken = default)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            var response = await _httpClient.PostAsync("/api/health/fix", null, linked.Token);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<HealthFixResultDto>(linked.Token)
                   ?? new HealthFixResultDto();
        }

        public async Task<JsonElement> SetupOpenClawAsync(CancellationToken cancellationToken = default)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            var response = await _httpClient.PostAsync("/api/health/setup-openclaw", null, linked.Token);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(linked.Token);
            return JsonSerializer.Deserialize<JsonElement>(json);
        }

        private string GetPrimaryBaseUrl()
        {
            // Docker/k8s 部署：容器通过环境变量注入后端地址（服务名 DNS），
            // 必须优先于 settings 文件，否则容器内会回退到 127.0.0.1 导致 connection refused。
            // 合并后后端只有一个（Baihua.Server），配置键为 BaihuaServer__BaseUrl（旧键仅作兼容回退）。
            var envBase = Environment.GetEnvironmentVariable("BaihuaServer__BaseUrl")
                ?? Environment.GetEnvironmentVariable("FamilyApi__BaseUrl");
            if (!string.IsNullOrWhiteSpace(envBase))
            {
                return BaihuaEndpointHelper.NormalizeOutboundBaseUrl(envBase, _fallbackBaseUrl);
            }
            return BaihuaEndpointHelper.NormalizeOutboundBaseUrl(_settingsService.BackendUrl, _fallbackBaseUrl);
        }

        private void EnsurePrimaryBaseAddress()
        {
            var current = GetPrimaryBaseUrl();
            if (_httpClient.BaseAddress == null || _httpClient.BaseAddress.ToString().TrimEnd('/') != current)
            {
                _httpClient.BaseAddress = new Uri(current);
            }
        }

        private static bool ShouldFallback(System.Net.HttpStatusCode code)
        {
            return code == System.Net.HttpStatusCode.MethodNotAllowed ||
                   code == System.Net.HttpStatusCode.NotFound;
        }

        private async Task<HttpResponseMessage> GetWithFallbackAsync(string path, CancellationToken cancellationToken = default, HttpClient? client = null)
        {
            EnsurePrimaryBaseAddress();
            var primaryBaseUrl = GetPrimaryBaseUrl();
            var http = client ?? _httpClient;
            var response = await http.GetAsync(path, cancellationToken);
            if (!ShouldFallback(response.StatusCode) || primaryBaseUrl == _fallbackBaseUrl)
            {
                return response;
            }

            response.Dispose();
            using var fallbackClient = new HttpClient();
            fallbackClient.BaseAddress = new Uri(_fallbackBaseUrl);
            fallbackClient.Timeout = LongHttpTimeout;
            return await fallbackClient.GetAsync(path, cancellationToken);
        }

        private async Task<HttpResponseMessage> PostWithFallbackAsync(string path, HttpContent? body, CancellationToken cancellationToken = default, HttpClient? client = null)
        {
            EnsurePrimaryBaseAddress();
            var primaryBaseUrl = GetPrimaryBaseUrl();
            var http = client ?? _httpClient;
            var response = await http.PostAsync(path, body, cancellationToken);
            if (!ShouldFallback(response.StatusCode) || primaryBaseUrl == _fallbackBaseUrl)
            {
                return response;
            }

            response.Dispose();
            using var fallbackClient = new HttpClient();
            fallbackClient.BaseAddress = new Uri(_fallbackBaseUrl);
            fallbackClient.Timeout = LongHttpTimeout;
            if (body == null)
            {
                return await fallbackClient.PostAsync(path, null);
            }
            var fallbackBody = new StringContent(await body.ReadAsStringAsync(), Encoding.UTF8, "application/json");
            return await fallbackClient.PostAsync(path, fallbackBody);
        }
        #region Metrics Tracking

        /// <summary>
        /// 记录 API 调用到端到端追踪（指标由 MetricsRecordingHandler 自动记录）
        /// </summary>
        private void RecordApiCall(string endpoint, string method, long elapsedMs, bool success, int? statusCode = null, string? error = null)
        {

        }
        
        /// <summary>
        /// 包装 GET 请求并记录指标
        /// </summary>
        private async Task<HttpResponseMessage> GetWithMetricsAsync(string endpoint, CancellationToken cancellationToken = default, HttpClient? client = null)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var response = await GetWithFallbackAsync(endpoint, cancellationToken, client);
                stopwatch.Stop();
                RecordApiCall(endpoint, "GET", stopwatch.ElapsedMilliseconds, response.IsSuccessStatusCode, (int)response.StatusCode);
                return response;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                RecordApiCall(endpoint, "GET", stopwatch.ElapsedMilliseconds, false, null, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// 包装 POST 请求并记录指标
        /// </summary>
        private async Task<HttpResponseMessage> PostWithMetricsAsync(string endpoint, HttpContent? content, CancellationToken cancellationToken = default, HttpClient? client = null)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var response = await PostWithFallbackAsync(endpoint, content, cancellationToken, client);
                stopwatch.Stop();
                RecordApiCall(endpoint, "POST", stopwatch.ElapsedMilliseconds, response.IsSuccessStatusCode, (int)response.StatusCode);
                return response;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                RecordApiCall(endpoint, "POST", stopwatch.ElapsedMilliseconds, false, null, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// 包装 DELETE 请求并记录指标
        /// </summary>
        private async Task<HttpResponseMessage> DeleteWithMetricsAsync(string endpoint, CancellationToken cancellationToken = default)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var response = await _httpClient.DeleteAsync(endpoint, cancellationToken);
                stopwatch.Stop();
                RecordApiCall(endpoint, "DELETE", stopwatch.ElapsedMilliseconds, response.IsSuccessStatusCode, (int)response.StatusCode);
                return response;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                RecordApiCall(endpoint, "DELETE", stopwatch.ElapsedMilliseconds, false, null, ex.Message);
                throw;
            }
        }

        #endregion

        public async Task<byte[]?> SynthesizeSpeechAsync(string text, string voice, float speed = 1.0f, CancellationToken cancellationToken = default)
        {
            var payload = new { text, voice, speed };
            var response = await _aiHttpClient.PostAsJsonAsync("/api/ai/tts/speech", payload, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("TTS API returned {Status}", response.StatusCode);
                return null;
            }
            return await response.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        public async Task<List<TtsVoice>?> GetTtsVoicesAsync(CancellationToken cancellationToken = default)
        {
            var response = await _aiHttpClient.GetAsync("/api/ai/tts/voices", cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var list = await response.Content.ReadFromJsonAsync<TtsVoiceList>(cancellationToken: cancellationToken);
            return list?.Voices;
        }

    }
}
