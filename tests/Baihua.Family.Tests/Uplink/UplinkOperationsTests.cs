using System.Net;
using Baihua.Contracts.Uplink;
using Baihua.Core.Security;
using Baihua.Core.Services;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Vault.Services.Uplink;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Uplink;

/// <summary>
/// 上行运维能力：取消/重试的边界、忽略清单、以及本地跳过与云端冲突的分类计数。
/// </summary>
public class UplinkOperationsTests
{
    [Fact]
    public async Task Cancel_UnknownOrFinishedJob_IsRejected()
    {
        var fixture = await Fixture.CreateAsync();

        var missing = await fixture.Service.CancelAsync("job_none");
        Assert.Equal(404, missing.StatusCode);

        await fixture.SeedJobAsync("job_done", "succeeded");
        var finished = await fixture.Service.CancelAsync("job_done");
        Assert.Equal(400, finished.StatusCode);

        // 排队中但不是本进程发起的（例如服务重启后）：不允许假装能取消
        await fixture.SeedJobAsync("job_foreign", "running");
        var foreign = await fixture.Service.CancelAsync("job_foreign");
        Assert.Equal(400, foreign.StatusCode);
    }

    [Fact]
    public async Task Retry_UnknownOrRunningJob_IsRejected()
    {
        var fixture = await Fixture.CreateAsync();

        var missing = await fixture.Service.RetryAsync("job_none");
        Assert.Equal(404, missing.StatusCode);

        await fixture.SeedJobAsync("job_running", "running");
        var running = await fixture.Service.RetryAsync("job_running");
        Assert.Equal(400, running.StatusCode);
    }

    [Fact]
    public async Task IgnoredPaths_ArePerVault_AndRemovable()
    {
        var fixture = await Fixture.CreateAsync();

        Assert.False(await fixture.Store.AddIgnoredAsync("v1", ""));
        Assert.True(await fixture.Store.AddIgnoredAsync("v1", "notes/重复.md"));
        Assert.False(await fixture.Store.AddIgnoredAsync("v1", "notes/重复.md"));
        await fixture.Store.AddIgnoredAsync("v2", "notes/重复.md");

        Assert.Single(await fixture.Store.GetIgnoredPathsAsync("v1"));
        Assert.Contains("notes/重复.md", await fixture.Store.GetIgnoredPathsAsync("v1"));

        Assert.True(await fixture.Store.RemoveIgnoredAsync("v1", "notes/重复.md"));
        Assert.Empty(await fixture.Store.GetIgnoredPathsAsync("v1"));
        Assert.Single(await fixture.Store.GetIgnoredPathsAsync("v2"));
        Assert.False(await fixture.Store.RemoveIgnoredAsync("v1", "notes/不存在.md"));
    }

    [Fact]
    public async Task Job_SplitsLocalSkipsAndIgnoredFromCloudConflicts()
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.SeedJobAsync("job_kinds", "succeeded", new List<UplinkConflictDto>
        {
            new() { Path = "cloud-native.md", Reason = "cloud-native" },
            new() { Path = "cloud-edited.md", Reason = "cloud-edited" },
            new() { Path = "local-empty.md", Reason = "空文件", Kind = "localSkip" },
            new() { Path = "ignored.md", Reason = "已在忽略清单", Kind = "ignored" },
            // 旧任务没有 Kind 字段：按云端冲突处理，保证老记录的口径不变
            new() { Path = "legacy.md", Reason = "other-source", Kind = null! }
        });

        var job = await fixture.Service.GetJobAsync("job_kinds");
        Assert.NotNull(job);
        Assert.Equal(3, job!.Conflicts);
        Assert.Equal(1, job.LocalSkipped);
        Assert.Equal(1, job.Ignored);
        Assert.Equal(3, job.ConflictList.Count);
        Assert.DoesNotContain(job.ConflictList, c => c.Path == "local-empty.md");
        Assert.Single(job.LocalSkipList);
        Assert.Equal("local-empty.md", job.LocalSkipList[0].Path);
    }

    [Fact]
    public async Task ConflictDetail_ReadsLocalNote_AndRejectsEscape()
    {
        var fixture = await Fixture.CreateAsync();
        var vaultPath = Path.Combine(Path.GetTempPath(), "bh-uplink-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(vaultPath, "notes", "sub"));
        await File.WriteAllTextAsync(Path.Combine(vaultPath, "notes", "sub", "本地.md"), "本地正文\n");

        try
        {
            await fixture.SeedVaultAsync("v1", vaultPath);

            var badPath = await fixture.Service.GetConflictDetailAsync("job_x", "../outside.md");
            Assert.Equal(400, badPath.StatusCode);

            var missingJob = await fixture.Service.GetConflictDetailAsync("job_none", "sub/a");
            Assert.Equal(404, missingJob.StatusCode);

            await fixture.SeedJobAsync("job_local", "succeeded");
            var detail = await fixture.Service.GetConflictDetailAsync("job_local", "sub/本地");
            Assert.Equal(200, detail.StatusCode);
            Assert.Equal("本地正文\n", detail.Value!.LocalContent);
            // 未绑定花阁：云端侧为 null，不报错
            Assert.Null(detail.Value.RemoteContent);

            // 本地文件已删除：正文为 null，而不是抛错
            var missing = await fixture.Service.GetConflictDetailAsync("job_local", "sub/没有");
            Assert.Equal(200, missing.StatusCode);
            Assert.Null(missing.Value!.LocalContent);
        }
        finally
        {
            Directory.Delete(vaultPath, true);
        }
    }

    private sealed class Fixture
    {
        private readonly IDbContextFactory<VaultDbContext> _dbFactory;
        public required UplinkTargetStore Store { get; init; }
        public required VaultUplinkService Service { get; init; }

        private Fixture(IDbContextFactory<VaultDbContext> dbFactory) => _dbFactory = dbFactory;

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<VaultDbContext>().UseSqlite(connection).Options;
            await using (var db = new VaultDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
            }

            var factory = new PooledDbContextFactory<VaultDbContext>(options);
            var store = new UplinkTargetStore(factory,
                new ApiKeyProtectionService(NullLogger<ApiKeyProtectionService>.Instance),
                NullLogger<UplinkTargetStore>.Instance);
            var client = new UplinkClient(new StubHttpClientFactory(), NullLogger<UplinkClient>.Instance);
            var settings = new VaultSettingsService(factory, NullLogger<VaultSettingsService>.Instance);
            var service = new VaultUplinkService(factory, settings, store, client, NullLogger<VaultUplinkService>.Instance);

            return new Fixture(factory) { Store = store, Service = service };
        }

        public async Task SeedVaultAsync(string vaultId, string path)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            db.Vaults.Add(new Baihua.Data.Entities.Vault
            {
                VaultId = vaultId,
                Name = "测试库",
                Path = path,
                Industry = "中医",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedJobAsync(string jobId, string status, List<UplinkConflictDto>? notes = null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            db.UplinkTransfers.Add(new UplinkTransfer
            {
                JobId = jobId,
                SourceId = "ul_test",
                VaultId = "v1",
                VaultName = "测试库",
                Mode = "merge",
                Status = status,
                Phase = status,
                ConflictsJson = notes == null ? "[]" : System.Text.Json.JsonSerializer.Serialize(notes),
                StartedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler());
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }
}
