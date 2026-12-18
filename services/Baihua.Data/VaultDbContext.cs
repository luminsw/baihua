using Microsoft.EntityFrameworkCore;
using Baihua.Data.Entities;

namespace Baihua.Data;

public class VaultDbContext : DbContext
{
    public VaultDbContext(DbContextOptions<VaultDbContext> options) : base(options)
    {
    }

    public VaultDbContext()
    {
    }

    public DbSet<Vault> Vaults => Set<Vault>();
    public DbSet<NoteEmbedding> NoteEmbeddings => Set<NoteEmbedding>();

    /// <summary>花阁上行目标（绑定凭据）</summary>
    public DbSet<UplinkTarget> UplinkTargets => Set<UplinkTarget>();

    /// <summary>花阁上行任务历史</summary>
    public DbSet<UplinkTransfer> UplinkTransfers => Set<UplinkTransfer>();

    public DbSet<UplinkIgnoredNote> UplinkIgnoredNotes => Set<UplinkIgnoredNote>();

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

        modelBuilder.Entity<Vault>(entity =>
        {
            entity.ToTable("Vaults");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.VaultId).IsUnique();
            entity.HasIndex(e => e.IsActive);
            // 未删除的知识库：路径与名称都必须唯一。
            // 没有这两个约束时，并发的「扫描磁盘登记知识库」（启动编排 + /vault-settings/vaults/sync）
            // 会各自读到空快照后重复插入，界面上同一条知识库出现两张卡片。
            // 部分唯一索引只约束未删除行，回收站允许多条同名/同路径。
            entity.HasIndex(e => e.Path)
                .IsUnique()
                .HasDatabaseName("UX_Vaults_Path_Active")
                .HasFilter("\"IsDeleted\" = false");
            entity.HasIndex(e => e.Name)
                .IsUnique()
                .HasDatabaseName("UX_Vaults_Name_Active")
                .HasFilter("\"IsDeleted\" = false");

            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Path).HasMaxLength(1000).IsRequired();
            entity.Property(e => e.IsActive).HasDefaultValue(false);
            entity.Property(e => e.Tags).HasMaxLength(500).HasDefaultValue("");
            entity.Property(e => e.Industry).HasMaxLength(100).HasDefaultValue("");
            entity.Property(e => e.Source).HasMaxLength(20).HasDefaultValue("local");
            entity.Property(e => e.PushedByDeviceId).HasMaxLength(100).HasDefaultValue("");
            entity.Property(e => e.PushedByDeviceName).HasMaxLength(200).HasDefaultValue("");
            entity.Property(e => e.PushedAt).IsRequired(false);
            entity.Property(e => e.IsDeleted).HasDefaultValue(false);
            entity.Property(e => e.DeletedAt).IsRequired(false);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<NoteEmbedding>(entity =>
        {
            entity.ToTable("NoteEmbeddings");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.VaultId, e.NotePath }).IsUnique();

            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.NotePath).HasMaxLength(500).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<UplinkTarget>(entity =>
        {
            entity.ToTable("UplinkTargets");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SourceId).IsUnique();
            entity.HasIndex(e => e.Status);

            entity.Property(e => e.SourceId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.SourceName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Endpoint).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Industry).HasMaxLength(100).IsRequired();
            entity.Property(e => e.IndustriesCsv).HasMaxLength(300).IsRequired().HasDefaultValue("");
            entity.Property(e => e.VaultName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.PrivateKeyEncrypted).IsRequired();
            entity.Property(e => e.PublicKeyFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(20).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(1000).IsRequired().HasDefaultValue("");
        });

        modelBuilder.Entity<UplinkTransfer>(entity =>
        {
            entity.ToTable("UplinkTransfers");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.JobId).IsUnique();
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.StartedAt);

            entity.Property(e => e.JobId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.SourceId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.VaultName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Mode).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Phase).HasMaxLength(100).IsRequired().HasDefaultValue("");
            entity.Property(e => e.Error).HasMaxLength(1000).IsRequired().HasDefaultValue("");
            entity.Property(e => e.ConflictsJson).IsRequired().HasDefaultValue("");
        });

        modelBuilder.Entity<UplinkIgnoredNote>(entity =>
        {
            entity.ToTable("UplinkIgnoredNotes");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.VaultId, e.NotePath }).IsUnique();

            entity.Property(e => e.VaultId).HasMaxLength(50).IsRequired();
            entity.Property(e => e.NotePath).HasMaxLength(500).IsRequired();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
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
            if (entry.Entity is Vault vault)
            {
                vault.UpdatedAt = DateTime.UtcNow;
            }
            else if (entry.Entity is NoteEmbedding noteEmbedding)
            {
                noteEmbedding.UpdatedAt = DateTime.UtcNow;
            }
        }
    }
}