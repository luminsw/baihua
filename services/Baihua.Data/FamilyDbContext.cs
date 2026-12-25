using Microsoft.EntityFrameworkCore;
using Baihua.Data.Entities;

namespace Baihua.Data;

public class FamilyDbContext : DbContext
{
    public FamilyDbContext(DbContextOptions<FamilyDbContext> options) : base(options)
    {
    }

    public FamilyDbContext()
    {
    }

    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<OpenClawTask> OpenClawTasks => Set<OpenClawTask>();
    public DbSet<LocalModelRegistry> LocalModelRegistries => Set<LocalModelRegistry>();
    public DbSet<LearnerProfile> LearnerProfiles => Set<LearnerProfile>();
    public DbSet<Achievement> Achievements => Set<Achievement>();
    public DbSet<StudyActivity> StudyActivities => Set<StudyActivity>();
    public DbSet<CardReviewState> CardReviewStates => Set<CardReviewState>();
    public DbSet<OnboardingState> OnboardingStates => Set<OnboardingState>();
    public DbSet<InitTaskProgress> InitTaskProgresses => Set<InitTaskProgress>();

    public DbSet<AuthorizedDevice> AuthorizedDevices => Set<AuthorizedDevice>();
    public DbSet<DeviceSyncLog> DeviceSyncLogs => Set<DeviceSyncLog>();
    public DbSet<ServerAddressSetting> ServerAddressSettings => Set<ServerAddressSetting>();
    public DbSet<ChatMemoryEntry> ChatMemoryEntries => Set<ChatMemoryEntry>();

    public DbSet<Master> Masters => Set<Master>();
    public DbSet<MasterConversation> MasterConversations => Set<MasterConversation>();
    public DbSet<StageSummary> StageSummaries => Set<StageSummary>();
    public DbSet<ApprenticeProfile> ApprenticeProfiles => Set<ApprenticeProfile>();
    public DbSet<ExamCheckpoint> ExamCheckpoints => Set<ExamCheckpoint>();

    public DbSet<VaultFocusState> VaultFocusStates => Set<VaultFocusState>();
    public DbSet<VaultFreeState> VaultFreeStates => Set<VaultFreeState>();
    public DbSet<CheckinMakeupRecord> CheckinMakeupRecords => Set<CheckinMakeupRecord>();
    public DbSet<FamilyReward> FamilyRewards => Set<FamilyReward>();
    public DbSet<RewardClaim> RewardClaims => Set<RewardClaim>();
    public DbSet<TodoItem> TodoItems => Set<TodoItem>();
    public DbSet<TodoGoal> TodoGoals => Set<TodoGoal>();

    // 股票账本：持仓 + 交易流水
    public DbSet<StockHolding> StockHoldings => Set<StockHolding>();
    public DbSet<StockTrade> StockTrades => Set<StockTrade>();
    public DbSet<StockAccountCash> StockAccountCashes => Set<StockAccountCash>();
    public DbSet<StockCapitalFlow> StockCapitalFlows => Set<StockCapitalFlow>();
    public DbSet<StockDailySnapshot> StockDailySnapshots => Set<StockDailySnapshot>();
    public DbSet<StockBenchmarkDaily> StockBenchmarkDailies => Set<StockBenchmarkDaily>();
    public DbSet<StockRuleSignal> StockRuleSignals => Set<StockRuleSignal>();
    public DbSet<StockAiRecommendation> StockAiRecommendations => Set<StockAiRecommendation>();
    public DbSet<StockSnapshotHolding> StockSnapshotHoldings => Set<StockSnapshotHolding>();
    public DbSet<StockAllocationPolicy> StockAllocationPolicies => Set<StockAllocationPolicy>();
    public DbSet<StockHoldingPlan> StockHoldingPlans => Set<StockHoldingPlan>();
    public DbSet<StockRuleSetting> StockRuleSettings => Set<StockRuleSetting>();
    public DbSet<StockRuleKnobSetting> StockRuleKnobSettings => Set<StockRuleKnobSetting>();

    // 影子模拟盘：虚拟组合与真实账本完全隔离（独立表）
    public DbSet<StockShadowConfig> StockShadowConfigs => Set<StockShadowConfig>();
    public DbSet<StockShadowHolding> StockShadowHoldings => Set<StockShadowHolding>();
    public DbSet<StockShadowTrade> StockShadowTrades => Set<StockShadowTrade>();
    public DbSet<StockShadowSnapshot> StockShadowSnapshots => Set<StockShadowSnapshot>();

    // 行情与持仓分析报告：AI 写入、人和其它 AI 回读（独立表，不参与账本计算）
    public DbSet<StockAnalysisReport> StockAnalysisReports => Set<StockAnalysisReport>();

    // 公司记账：账套 / 税务参数 / 资金账户 / 流水 / 发票（与家庭记账 JSON 文件独立）
    public DbSet<CompanyBook> CompanyBooks => Set<CompanyBook>();
    public DbSet<CompanyTaxSetting> CompanyTaxSettings => Set<CompanyTaxSetting>();
    public DbSet<CompanyAccount> CompanyAccounts => Set<CompanyAccount>();
    public DbSet<CompanyCategory> CompanyCategories => Set<CompanyCategory>();
    public DbSet<CompanyTransaction> CompanyTransactions => Set<CompanyTransaction>();
    public DbSet<CompanyInvoice> CompanyInvoices => Set<CompanyInvoice>();

    // 家庭病历本：成员档案 + 病历记录 + AI 诊断
    public DbSet<MedicalMember> MedicalMembers => Set<MedicalMember>();
    public DbSet<MedicalRecord> MedicalRecords => Set<MedicalRecord>();
    public DbSet<AiDiagnosis> AiDiagnoses => Set<AiDiagnosis>();

    public DbSet<ServerPeer> ServerPeers => Set<ServerPeer>();
    public DbSet<ServerMessage> ServerMessages => Set<ServerMessage>();

    // 多行业选择题题库（学习模块）：行业无关，中医（经方）是第一个实例
    public DbSet<QuizIndustry> QuizIndustries => Set<QuizIndustry>();
    public DbSet<QuizBank> QuizBanks => Set<QuizBank>();
    public DbSet<QuizItem> QuizItems => Set<QuizItem>();
    public DbSet<QuizQuestion> QuizQuestions => Set<QuizQuestion>();
    public DbSet<QuizAttempt> QuizAttempts => Set<QuizAttempt>();

    // 测速历史（BenchmarkRepository 使用）
    public DbSet<BenchmarkSessionEntity> BenchmarkSessions => Set<BenchmarkSessionEntity>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            Baihua.Data.DbConnections.Configure(optionsBuilder);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<TaskEntity>(entity =>
        {
            entity.ToTable("Tasks");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TaskId).IsUnique();
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);

            entity.Property(e => e.TaskId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.TaskType).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(50).IsRequired().HasDefaultValue("Pending");
            entity.Property(e => e.Progress).HasDefaultValue(0);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<OpenClawTask>(entity =>
        {
            entity.ToTable("OpenClawTasks");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TaskId).IsUnique();
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);

            entity.Property(e => e.TaskId).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Prompt).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(50).IsRequired().HasDefaultValue("pending");
            entity.Property(e => e.ReportPath).HasMaxLength(1000);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 本地大模型注册表（Agent 经 MCP 写入，(Tool, ModelId) 幂等 upsert）
        modelBuilder.Entity<LocalModelRegistry>(entity =>
        {
            entity.ToTable("LocalModelRegistries");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Tool, e.ModelId }).IsUnique();

            entity.Property(e => e.Tool).HasMaxLength(64).IsRequired();
            entity.Property(e => e.ModelId).HasMaxLength(128).IsRequired();
            entity.Property(e => e.DisplayName).HasMaxLength(128).IsRequired();
            entity.Property(e => e.Endpoint).HasMaxLength(256).IsRequired();
            entity.Property(e => e.ParameterSize).HasMaxLength(32);
            entity.Property(e => e.Quantization).HasMaxLength(32);
            entity.Property(e => e.Usage).HasMaxLength(32);
            entity.Property(e => e.Capabilities).HasMaxLength(256);
            entity.Property(e => e.Notes).HasMaxLength(512);
            entity.Property(e => e.RegisteredBy).HasMaxLength(64).IsRequired().HasDefaultValue("");
            entity.Property(e => e.RegisteredAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<OnboardingState>(entity =>
        {
            entity.ToTable("OnboardingStates");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.IsCompleted).HasDefaultValue(false);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<InitTaskProgress>(entity =>
        {
            entity.ToTable("InitTaskProgresses");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TaskId).IsUnique();

            entity.Property(e => e.TaskId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.TaskType).HasMaxLength(50).IsRequired();
            entity.Property(e => e.IsCompleted).HasDefaultValue(false);
            entity.Property(e => e.IsSkipped).HasDefaultValue(false);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<LearnerProfile>(entity =>
        {
            entity.ToTable("LearnerProfiles");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Name);

            entity.Property(e => e.Name).HasMaxLength(50).IsRequired();
            entity.Property(e => e.AvatarEmoji).HasMaxLength(10);
            entity.Property(e => e.Color).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<Achievement>(entity =>
        {
            entity.ToTable("Achievements");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.LearnerId, e.Key }).IsUnique();

            entity.Property(e => e.Key).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Title).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.Icon).HasMaxLength(20);
            entity.Property(e => e.Tier).HasMaxLength(20);
            entity.Property(e => e.Category).HasMaxLength(20);
            entity.Property(e => e.UnlockedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<StudyActivity>(entity =>
        {
            entity.ToTable("StudyActivities");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.LearnerId);
            entity.HasIndex(e => new { e.LearnerId, e.VaultId, e.CreatedAt });

            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.ActivityType).HasMaxLength(30).IsRequired();
            entity.Property(e => e.CardId).HasMaxLength(100);
            entity.Property(e => e.Result).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CardReviewState>(entity =>
        {
            entity.ToTable("CardReviewStates");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.LearnerId, e.VaultId, e.CardId }).IsUnique();
            entity.HasIndex(e => new { e.LearnerId, e.VaultId, e.NextReviewDate });

            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.CardId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.LastResult).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<AuthorizedDevice>(entity =>
        {
            entity.ToTable("AuthorizedDevices");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.DeviceId).IsUnique();
            entity.HasIndex(e => e.AccessToken).IsUnique();
            entity.HasIndex(e => e.Status);

            entity.Property(e => e.DeviceId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.DeviceName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.AccessToken).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(50).IsRequired().HasDefaultValue("Authorized");
            entity.Property(e => e.Role).HasMaxLength(20).IsRequired().HasDefaultValue("family");
            entity.Property(e => e.IpAddress).HasMaxLength(50);
            entity.Property(e => e.AuthorizedTime).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<DeviceSyncLog>(entity =>
        {
            entity.ToTable("DeviceSyncLogs");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.DeviceId);
            entity.HasIndex(e => e.SyncTime);

            entity.Property(e => e.DeviceId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.DeviceName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.IpAddress).HasMaxLength(50);
            entity.Property(e => e.VaultId).HasMaxLength(50);
            entity.Property(e => e.SyncType).HasMaxLength(50).IsRequired().HasDefaultValue("manifest");
            entity.Property(e => e.SyncTime).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ServerAddressSetting>(entity =>
        {
            entity.ToTable("ServerAddressSettings");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Domain).HasMaxLength(500).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Url).HasMaxLength(500).IsRequired().HasDefaultValue("");
            entity.Property(e => e.DisplayName).HasMaxLength(200).IsRequired().HasDefaultValue("");
            entity.Property(e => e.ServerInstanceId).HasMaxLength(100).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ChatMemoryEntry>(entity =>
        {
            entity.ToTable("ChatMemoryEntries");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SessionId, e.Round });

            entity.Property(e => e.SessionId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.UserSummary).IsRequired();
            entity.Property(e => e.AssistantSummary).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<Master>(entity =>
        {
            entity.ToTable("Masters");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MasterId).IsUnique();

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.MasterName).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Goal).IsRequired();
            entity.Property(e => e.Industry).HasMaxLength(50).IsRequired();
            entity.Property(e => e.CurrentStage).HasMaxLength(20).IsRequired().HasDefaultValue("入道");
            entity.Property(e => e.GraduatedStagesJson).IsRequired().HasDefaultValue("[]");
            entity.Property(e => e.Status).HasMaxLength(20).IsRequired().HasDefaultValue("active");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<MasterConversation>(entity =>
        {
            entity.ToTable("MasterConversations");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MasterId);
            entity.HasIndex(e => new { e.MasterId, e.CreatedAt });

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Role).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Content).IsRequired();
            entity.Property(e => e.Stage).HasMaxLength(20);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<StageSummary>(entity =>
        {
            entity.ToTable("StageSummaries");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.MasterId, e.StageName }).IsUnique();

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.StageName).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Summary).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ApprenticeProfile>(entity =>
        {
            entity.ToTable("ApprenticeProfiles");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MasterId).IsUnique();

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ExamCheckpoint>(entity =>
        {
            entity.ToTable("ExamCheckpoints");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MasterId);
            entity.HasIndex(e => new { e.MasterId, e.StageName });

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.StageName).HasMaxLength(20).IsRequired();
            entity.Property(e => e.WeakPointsJson).IsRequired().HasDefaultValue("[]");
            entity.Property(e => e.Advice).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<VaultFocusState>(entity =>
        {
            entity.ToTable("VaultFocusStates");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MasterId);
            entity.HasIndex(e => new { e.MasterId, e.VaultId }).IsUnique();

            entity.Property(e => e.MasterId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.VaultId).IsRequired();
            entity.Property(e => e.State).HasMaxLength(20).IsRequired().HasDefaultValue("focused");
            entity.Property(e => e.StageName).HasMaxLength(20);
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<VaultFreeState>(entity =>
        {
            entity.ToTable("VaultFreeStates");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.VaultId).IsUnique();

            entity.Property(e => e.VaultId).IsRequired();
            entity.Property(e => e.State).HasMaxLength(20).IsRequired().HasDefaultValue("discovered");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<TodoGoal>(entity =>
        {
            entity.ToTable("TodoGoals");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Title).HasMaxLength(200).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            // 删除目标时级联删除其下全部待办（SQLite 单级级联，无环，安全）
            entity.HasMany(e => e.Items)
                .WithOne(e => e.Goal)
                .HasForeignKey(e => e.GoalId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TodoItem>(entity =>
        {
            entity.ToTable("TodoItems");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Title).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Note).HasMaxLength(1000);
            entity.HasIndex(e => e.GoalId);
        });

        // 家庭病历本：成员档案 + 病历记录 + AI 诊断（删除成员时级联删除其病历与诊断）
        modelBuilder.Entity<MedicalMember>(entity =>
        {
            entity.ToTable("MedicalMembers");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Name);

            entity.Property(e => e.Name).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<MedicalRecord>(entity =>
        {
            entity.ToTable("MedicalRecords");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MemberId);
            entity.HasIndex(e => e.OccurredAt);

            entity.Property(e => e.Title).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.Member)
                .WithMany(m => m.Records)
                .HasForeignKey(e => e.MemberId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiDiagnosis>(entity =>
        {
            entity.ToTable("AiDiagnoses");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.MemberId);
            entity.HasIndex(e => new { e.MemberId, e.CreatedAt });

            entity.Property(e => e.SymptomText).IsRequired();
            entity.Property(e => e.AiResponse).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.Member)
                .WithMany(m => m.Diagnoses)
                .HasForeignKey(e => e.MemberId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 服务器互联（百花 ↔ 百花 互发消息）
        modelBuilder.Entity<ServerPeer>(entity =>
        {
            entity.ToTable("ServerPeers");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ServerId);

            entity.Property(e => e.ServerId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200);
            entity.Property(e => e.BaseUrl).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Token).HasMaxLength(500);
            entity.Property(e => e.Source).HasMaxLength(20).HasDefaultValue("manual");
            entity.Property(e => e.AddedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<ServerMessage>(entity =>
        {
            entity.ToTable("ServerMessages");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.PeerId);
            entity.HasIndex(e => new { e.PeerServerId, e.SentAtUtc });

            entity.Property(e => e.PeerServerId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.PeerName).HasMaxLength(200);
            entity.Property(e => e.Direction).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Content).IsRequired();
            entity.Property(e => e.SentAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // ── 多行业选择题题库（学习模块）──
        modelBuilder.Entity<QuizIndustry>(entity =>
        {
            entity.ToTable("QuizIndustries");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Code).IsUnique();

            entity.Property(e => e.Code).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<QuizBank>(entity =>
        {
            entity.ToTable("QuizBanks");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.IndustryId, e.Code }).IsUnique();
            entity.HasOne(e => e.Industry)
                .WithMany()
                .HasForeignKey(e => e.IndustryId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.Property(e => e.Code).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Version).HasMaxLength(20);
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<QuizItem>(entity =>
        {
            entity.ToTable("QuizItems");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BankId, e.ItemCode }).IsUnique();
            entity.HasOne(e => e.Bank)
                .WithMany()
                .HasForeignKey(e => e.BankId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.ItemCode).HasMaxLength(64).IsRequired();
            entity.Property(e => e.ItemType).HasMaxLength(32).IsRequired().HasDefaultValue("concept");
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Summary).HasMaxLength(500);
            entity.Property(e => e.ContentJson).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<QuizQuestion>(entity =>
        {
            entity.ToTable("QuizQuestions");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BankId, e.QuestionCode }).IsUnique();
            entity.HasIndex(e => e.BankId);
            entity.HasIndex(e => e.ItemId);
            entity.HasOne(e => e.Bank)
                .WithMany()
                .HasForeignKey(e => e.BankId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Item)
                .WithMany()
                .HasForeignKey(e => e.ItemId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.Property(e => e.QuestionCode).HasMaxLength(64).IsRequired();
            entity.Property(e => e.QuestionType).HasMaxLength(32).IsRequired().HasDefaultValue("single_choice");
            entity.Property(e => e.Target).HasMaxLength(32).IsRequired().HasDefaultValue("formula");
            entity.Property(e => e.Stem).IsRequired();
            entity.Property(e => e.OptionsJson).IsRequired();
            entity.Property(e => e.Analysis).IsRequired();
            entity.Property(e => e.Difficulty).HasDefaultValue(3);
            entity.Property(e => e.SourceRef).HasMaxLength(200);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<QuizAttempt>(entity =>
        {
            entity.ToTable("QuizAttempts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.LearnerId);
            entity.HasIndex(e => e.QuestionId);
            entity.HasIndex(e => new { e.LearnerId, e.BankId });
            entity.HasOne(e => e.Learner)
                .WithMany()
                .HasForeignKey(e => e.LearnerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Question)
                .WithMany()
                .HasForeignKey(e => e.QuestionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.SelectedKey).HasMaxLength(8).IsRequired();
            entity.Property(e => e.SessionId).HasMaxLength(64);
            entity.Property(e => e.AnsweredAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 股票账本（P1）：持仓按 (代码, 账户) 唯一（多账户可持同一代码），交易流水按 代码+日期 索引
        modelBuilder.Entity<StockHolding>(entity =>
        {
            entity.ToTable("StockHoldings");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Code, e.Account }).IsUnique();
            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Account).HasMaxLength(50).HasDefaultValue("");
            entity.Property(e => e.Note).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 持仓投资计划：(代码, 账户) 唯一，与持仓一一对应
        modelBuilder.Entity<StockHoldingPlan>(entity =>
        {
            entity.ToTable("StockHoldingPlans");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Code, e.Account }).IsUnique();
            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Account).HasMaxLength(50).HasDefaultValue("");
            entity.Property(e => e.ExitNote).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 投资政策单：单行（Id=1），ValueGeneratedNever 表示 Id 由代码指定而不是自增
        modelBuilder.Entity<StockAllocationPolicy>(entity =>
        {
            entity.ToTable("StockAllocationPolicies");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Note).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 规则阈值的本地覆盖：同样单行；五个阈值全可空（null = 跟代码默认）
        modelBuilder.Entity<StockRuleSetting>(entity =>
        {
            entity.ToTable("StockRuleSettings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 不进调参表的规则参数（减仓目标权重）：单行；可空（null = 跟代码默认）
        modelBuilder.Entity<StockRuleKnobSetting>(entity =>
        {
            entity.ToTable("StockRuleKnobSettings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<StockTrade>(entity =>
        {
            entity.ToTable("StockTrades");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Code);
            entity.HasIndex(e => new { e.Code, e.TradeDate });

            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Account).HasMaxLength(50).HasDefaultValue("");
            entity.Property(e => e.Side).HasMaxLength(10).IsRequired().HasDefaultValue("buy");
            entity.Property(e => e.Note).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 账户可用现金（可选）：权重分母 = 持仓市值 + 现金，未记录时退回「占持仓市值」
        modelBuilder.Entity<StockAccountCash>(entity =>
        {
            entity.ToTable("StockAccountCash");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Account).IsUnique();
            entity.Property(e => e.Account).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 出入金记录：累计净入金 = 本金，用于算真实收益
        modelBuilder.Entity<StockCapitalFlow>(entity =>
        {
            entity.ToTable("StockCapitalFlows");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Account, e.FlowDate });
            entity.Property(e => e.Account).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Type).HasMaxLength(10).IsRequired().HasDefaultValue("deposit");
            entity.Property(e => e.Note).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 日终快照：每天每账户一行，供净值曲线/区间收益；同一天重复记录则覆盖（upsert）
        modelBuilder.Entity<StockDailySnapshot>(entity =>
        {
            entity.ToTable("StockDailySnapshots");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SnapshotDate, e.Account }).IsUnique();
            entity.Property(e => e.Account).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 基准指数日收盘：同一天同一指数只留一行（重记即覆盖）
        modelBuilder.Entity<StockBenchmarkDaily>(entity =>
        {
            entity.ToTable("StockBenchmarkDailies");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.TradeDate, e.Code }).IsUnique();
            entity.HasIndex(e => e.TradeDate);
            entity.Property(e => e.Code).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 规则信号：每天每标的一行，事后用未来涨跌验证规则准不准
        modelBuilder.Entity<StockRuleSignal>(entity =>
        {
            entity.ToTable("StockRuleSignals");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SignalDate, e.Code, e.Account }).IsUnique();
            entity.HasIndex(e => e.SignalDate);
            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Account).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Action).HasMaxLength(10).IsRequired().HasDefaultValue("hold");
            entity.Property(e => e.Alert).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // AI 选股建议日志：一次模型调用一批，同批共享 BatchId；复盘按批统计方向命中率
        modelBuilder.Entity<StockAiRecommendation>(entity =>
        {
            entity.ToTable("StockAiRecommendations");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.BatchId);
            entity.HasIndex(e => e.GeneratedAt);
            // 同批同代码只留一行：模型偶发重复输出时由唯一索引兜底，而不是靠调用方去重
            entity.HasIndex(e => new { e.BatchId, e.Code }).IsUnique();
            entity.Property(e => e.BatchId).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Direction).HasMaxLength(8).IsRequired().HasDefaultValue("buy");
            entity.Property(e => e.ProviderId).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Model).HasMaxLength(100).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Strategy).HasMaxLength(30);
            entity.Property(e => e.Industry).HasMaxLength(30);
            entity.Property(e => e.Horizon).HasMaxLength(10);
            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Action).HasMaxLength(20).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Reason).HasMaxLength(200).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 快照日持仓明细：每天每账户每标的一行，供组合回放（重算权重/阈值）
        modelBuilder.Entity<StockSnapshotHolding>(entity =>
        {
            entity.ToTable("StockSnapshotHoldings");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SnapshotDate, e.Account, e.Code }).IsUnique();
            entity.HasIndex(e => e.SnapshotDate);
            entity.Property(e => e.Account).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Code).HasMaxLength(10).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<BenchmarkSessionEntity>(entity =>
        {
            entity.ToTable("BenchmarkSessions");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SessionId).IsUnique();
            entity.HasIndex(e => e.Category);
            entity.HasIndex(e => e.TestedAt);

            entity.Property(e => e.SessionId).HasMaxLength(20).IsRequired();
            entity.Property(e => e.ModelName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Category).HasMaxLength(50).IsRequired();
            entity.Property(e => e.ProviderId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.ModelId).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ResultsJson).IsRequired().HasDefaultValue("[]");
            entity.Property(e => e.TestedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // 公司记账：与家庭记账（JSON 文件）完全独立，所有表按 BookId 隔离
        modelBuilder.Entity<CompanyBook>(entity =>
        {
            entity.ToTable("CompanyBooks");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.IsDefault);
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.CompanyName).HasMaxLength(100).IsRequired().HasDefaultValue("");
            entity.Property(e => e.TaxNo).HasMaxLength(40).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Note).HasMaxLength(500).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CompanyTaxSetting>(entity =>
        {
            entity.ToTable("CompanyTaxSettings");
            entity.HasKey(e => e.BookId);
            entity.Property(e => e.BookId).ValueGeneratedNever();
            entity.Property(e => e.TaxpayerType).HasMaxLength(20).IsRequired().HasDefaultValue("small_scale");
            entity.Property(e => e.IncomeTaxKind).HasMaxLength(20).IsRequired().HasDefaultValue("corporate");
            entity.Property(e => e.IncomeTaxCollectionMode).HasMaxLength(20).IsRequired().HasDefaultValue("audit");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CompanyAccount>(entity =>
        {
            entity.ToTable("CompanyAccounts");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BookId, e.Name }).IsUnique();
            entity.HasIndex(e => new { e.BookId, e.SortOrder });
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Kind).HasMaxLength(20).IsRequired().HasDefaultValue("bank");
            entity.Property(e => e.Note).HasMaxLength(500).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CompanyCategory>(entity =>
        {
            entity.ToTable("CompanyCategories");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BookId, e.Type, e.Name }).IsUnique();
            entity.HasIndex(e => new { e.BookId, e.Type, e.SortOrder });
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Type).HasMaxLength(20).IsRequired().HasDefaultValue("expense");
            entity.Property(e => e.IsVatTaxable).HasDefaultValue(true);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CompanyTransaction>(entity =>
        {
            entity.ToTable("CompanyTransactions");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BookId, e.Date });
            entity.HasIndex(e => new { e.BookId, e.Type });
            entity.HasIndex(e => new { e.BookId, e.AccountId });
            entity.Property(e => e.Type).HasMaxLength(20).IsRequired().HasDefaultValue("expense");
            entity.Property(e => e.Category).HasMaxLength(50).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Counterparty).HasMaxLength(100);
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.ImportHash).HasMaxLength(64);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<CompanyInvoice>(entity =>
        {
            entity.ToTable("CompanyInvoices");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.BookId, e.IssueDate });
            entity.HasIndex(e => new { e.BookId, e.Direction });
            entity.HasIndex(e => new { e.BookId, e.Direction, e.Number }).IsUnique();
            entity.HasIndex(e => e.TransactionId);
            entity.Property(e => e.Direction).HasMaxLength(20).IsRequired().HasDefaultValue("output");
            entity.Property(e => e.Kind).HasMaxLength(20).IsRequired().HasDefaultValue("general");
            entity.Property(e => e.Number).HasMaxLength(40).IsRequired();
            entity.Property(e => e.InvoiceCode).HasMaxLength(40);
            entity.Property(e => e.CounterpartyName).HasMaxLength(100).IsRequired().HasDefaultValue("");
            entity.Property(e => e.CounterpartyTaxNo).HasMaxLength(40);
            entity.Property(e => e.ItemName).HasMaxLength(100);
            entity.Property(e => e.Status).HasMaxLength(10).IsRequired().HasDefaultValue("valid");
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.AttachmentFileName).HasMaxLength(200);
            entity.Property(e => e.AttachmentContentType).HasMaxLength(100);
            entity.Property(e => e.AttachmentSha256).HasMaxLength(64);
            entity.Property(e => e.AttachmentStoredName).HasMaxLength(80);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });
    }

    public override int SaveChanges()
    {
        UpdateTimestamps();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        UpdateTimestamps();
        return base.SaveChangesAsync(cancellationToken);
    }

    private void UpdateTimestamps()
    {
        var entries = ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Modified);

        foreach (var entry in entries)
        {
            if (entry.Entity is TaskEntity task)
                task.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is OnboardingState onboarding)
                onboarding.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is InitTaskProgress initTask)
                initTask.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is CardReviewState reviewState)
                reviewState.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is AuthorizedDevice device)
                device.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is ServerAddressSetting setting)
                setting.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is Master master)
                master.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is ApprenticeProfile profile)
                profile.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is MedicalMember medicalMember)
                medicalMember.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is MedicalRecord medicalRecord)
                medicalRecord.UpdatedAt = DateTime.UtcNow;
            else if (entry.Entity is StockHolding stockHolding)
                stockHolding.UpdatedAt = DateTime.UtcNow;
        }
    }
}
