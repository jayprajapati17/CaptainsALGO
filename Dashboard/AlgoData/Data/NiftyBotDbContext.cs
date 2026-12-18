using AlgoData.Models;
using Microsoft.EntityFrameworkCore;

namespace AlgoData.Data;

public sealed class NiftyBotDbContext : DbContext
{
    public DbSet<PositionEntity> Positions => Set<PositionEntity>();
    public DbSet<SignalLogEntity> SignalLogs => Set<SignalLogEntity>();
    public DbSet<DailyCprEntity> DailyCprs => Set<DailyCprEntity>();
    public DbSet<PcrSnapshotEntity> PcrSnapshots => Set<PcrSnapshotEntity>();
    public DbSet<AccessTokenEntity> AccessTokens => Set<AccessTokenEntity>();
    public DbSet<AppSettingEntity> AppSettings => Set<AppSettingEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();
    public DbSet<BrokerAccountEntity> BrokerAccounts => Set<BrokerAccountEntity>();
    public DbSet<UserStrategyPrefEntity> UserStrategyPrefs => Set<UserStrategyPrefEntity>();
    public DbSet<UserTradeSettingEntity> UserTradeSettings => Set<UserTradeSettingEntity>();

    public NiftyBotDbContext(DbContextOptions<NiftyBotDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // ---- Positions ----
        modelBuilder.Entity<PositionEntity>(e =>
        {
            e.ToTable("Positions");
            e.HasKey(p => p.Id);

            // Enum -> NVARCHAR text, values must match the CHECK constraints
            // in schema-sqlserver.sql exactly.
            e.Property(p => p.Strategy).HasConversion<string>().HasColumnName("Strategy").IsRequired();
            e.Property(p => p.Leg).HasConversion<string>().HasColumnName("Leg");
            e.Property(p => p.OptionType).HasConversion<string>().HasColumnName("OptionType").IsRequired();
            e.Property(p => p.Confidence).HasConversion<string>().HasColumnName("Confidence");
            e.Property(p => p.Status).HasConversion<string>().HasColumnName("Status").IsRequired();

            e.Property(p => p.Direction).HasColumnName("Direction").IsRequired();
            e.Property(p => p.Underlying).HasColumnName("Underlying").IsRequired(); // >>> NEW (multi-instrument)
            e.Property(p => p.InstrumentKey).HasColumnName("InstrumentKey").IsRequired();
            e.Property(p => p.TradingSymbol).HasColumnName("TradingSymbol").IsRequired();
            e.Property(p => p.Strike).HasColumnName("Strike").IsRequired();
            e.Property(p => p.Expiry).HasColumnName("Expiry").IsRequired();
            e.Property(p => p.LotSize).HasColumnName("LotSize").IsRequired();

            e.Property(p => p.SpotAtEntry).HasColumnName("SpotAtEntry").HasColumnType("decimal(18,2)").IsRequired();
            e.Property(p => p.EntryPremium).HasColumnName("EntryPremium").HasColumnType("decimal(18,2)").IsRequired();
            e.Property(p => p.EntryTime).HasColumnName("EntryTime").IsRequired();

            e.Property(p => p.AdxAtEntry).HasColumnName("AdxAtEntry");
            e.Property(p => p.AdxNCandlesAgo).HasColumnName("AdxNCandlesAgo");
            e.Property(p => p.BrokenLevel).HasColumnName("BrokenLevel").HasColumnType("decimal(18,2)");

            e.Property(p => p.LastKnownPremium).HasColumnName("LastKnownPremium").HasColumnType("decimal(18,2)").IsRequired();
            e.Property(p => p.LastUpdateTime).HasColumnName("LastUpdateTime").IsRequired();

            e.Property(p => p.StopLossPremium).HasColumnName("StopLossPremium").HasColumnType("decimal(18,2)");
            e.Property(p => p.StopLossSpot).HasColumnName("StopLossSpot").HasColumnType("decimal(18,2)");
            e.Property(p => p.PeakPremium).HasColumnName("PeakPremium").HasColumnType("decimal(18,2)");
            e.Property(p => p.PeakSpot).HasColumnName("PeakSpot").HasColumnType("decimal(18,2)");

            e.Property(p => p.ExitPremium).HasColumnName("ExitPremium").HasColumnType("decimal(18,2)");
            e.Property(p => p.ExitTime).HasColumnName("ExitTime");
            e.Property(p => p.ExitReason).HasColumnName("ExitReason");
            e.Property(p => p.FinalPnlRupees).HasColumnName("FinalPnlRupees").HasColumnType("decimal(18,2)");
            e.Property(p => p.FinalPnlPercent).HasColumnName("FinalPnlPercent");

            e.Property(p => p.CreatedAt).HasColumnName("CreatedAt").IsRequired();
            e.Property(p => p.UserId).HasColumnName("UserId");
            e.Property(p => p.SourcePositionId).HasColumnName("SourcePositionId");

            // Computed, not-mapped convenience properties.
            e.Ignore(p => p.LivePnlRupees);
            e.Ignore(p => p.LivePnlPercent);

            e.HasIndex(p => p.Status);
            e.HasIndex(p => p.EntryTime);
            e.HasIndex(p => p.Strategy);
            e.HasIndex(p => p.Underlying); // >>> NEW (multi-instrument): Dashboard will filter by this
            e.HasIndex(p => p.UserId);
            e.HasIndex(p => p.SourcePositionId);
        });

        // ---- SignalLog ----
        modelBuilder.Entity<SignalLogEntity>(e =>
        {
            e.ToTable("SignalLog"); // singular, matches schema-sqlserver.sql
            e.HasKey(s => s.Id);

            e.Property(s => s.Strategy).HasConversion<string>().IsRequired();
            e.Property(s => s.Underlying).HasColumnName("Underlying").IsRequired(); // >>> NEW (multi-instrument)
            e.Property(s => s.Confidence).HasConversion<string>();
            e.Property(s => s.Direction).IsRequired();
            e.Property(s => s.SignalTime).IsRequired();
            e.Property(s => s.SpotPrice).HasColumnType("decimal(18,2)").IsRequired();
            e.Property(s => s.BrokenLevel).HasColumnType("decimal(18,2)");

            e.HasIndex(s => s.SignalTime);
            e.HasIndex(s => s.Strategy);
            e.HasIndex(s => s.Underlying); // >>> NEW (multi-instrument)
        });

        // ---- DailyCpr ----
        modelBuilder.Entity<DailyCprEntity>(e =>
        {
            e.ToTable("DailyCpr");
            e.HasKey(c => c.Id);

            e.Property(c => c.Label).HasConversion<string>().IsRequired();
            e.Property(c => c.ForTradingDay).IsRequired();
            e.Property(c => c.Reading).IsRequired();
            e.Property(c => c.BiasNote).IsRequired();

            foreach (var moneyProp in new[] { nameof(DailyCprEntity.SourceHigh), nameof(DailyCprEntity.SourceLow),
                         nameof(DailyCprEntity.SourceClose), nameof(DailyCprEntity.CPRPivot), nameof(DailyCprEntity.Tc),
                         nameof(DailyCprEntity.Bc), nameof(DailyCprEntity.R1), nameof(DailyCprEntity.S1),
                         nameof(DailyCprEntity.R2), nameof(DailyCprEntity.S2) })
            {
                e.Property(moneyProp).HasColumnType("decimal(18,2)");
            }

            e.HasIndex(c => c.ForTradingDay);
            e.Property(c => c.Underlying).HasMaxLength(20).IsRequired();
            e.HasIndex(c => new { c.ForTradingDay, c.Label, c.Underlying }).IsUnique();
        });

        // ---- PcrSnapshot ----
        modelBuilder.Entity<PcrSnapshotEntity>(e =>
        {
            e.ToTable("PcrSnapshot");
            e.HasKey(x => x.Id);
            e.Property(x => x.Underlying).HasMaxLength(20).IsRequired();
            e.Property(x => x.Label).HasMaxLength(20).IsRequired();
            foreach (var prop in new[] { nameof(PcrSnapshotEntity.Spot), nameof(PcrSnapshotEntity.SupportStrike), nameof(PcrSnapshotEntity.ResistanceStrike) })
                e.Property(prop).HasColumnType("decimal(18,2)");
            e.Property(x => x.TotalCallOi).HasColumnType("decimal(18,0)");
            e.Property(x => x.TotalPutOi).HasColumnType("decimal(18,0)");
            e.HasIndex(x => new { x.Underlying, x.Time });
        });

        // ---- AccessTokens ----
        modelBuilder.Entity<AccessTokenEntity>(e =>
        {
            e.ToTable("AccessTokens");
            e.HasKey(t => t.Id);

            e.Property(t => t.TokenDate).IsRequired();
            e.Property(t => t.Token).IsRequired();
            e.Property(t => t.GeneratedAt).IsRequired();

            e.HasIndex(t => t.TokenDate).IsUnique();
        });

        // ---- AppSettings (DB-backed Upstox/Telegram/Strategy configuration) ----
        modelBuilder.Entity<AppSettingEntity>(e =>
        {
            e.ToTable("AppSettings");
            e.HasKey(a => a.Id);

            e.Property(a => a.Section).HasMaxLength(100).IsRequired();
            e.Property(a => a.Key).HasMaxLength(150).IsRequired();
            e.Property(a => a.ValueType).HasMaxLength(20).IsRequired();
            e.Property(a => a.GroupName).HasMaxLength(100).IsRequired();
            e.Property(a => a.Description).HasMaxLength(500).IsRequired();
            e.Property(a => a.UpdatedAt).IsRequired();

            e.HasIndex(a => new { a.Section, a.Key }).IsUnique();
        });

        // ---- Users and audit log (Dashboard login). Created by UserSchema.EnsureAsync. ----
        modelBuilder.Entity<UserEntity>(e =>
        {
            e.ToTable("AppUsers");
            e.HasKey(u => u.Id);
            e.Property(u => u.Email).HasMaxLength(200).IsRequired();
            e.Property(u => u.DisplayName).HasMaxLength(100).IsRequired();
            e.Property(u => u.PasswordHash).HasMaxLength(400).IsRequired();
            e.Property(u => u.Role).HasMaxLength(20).IsRequired();
            e.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<AuditLogEntity>(e =>
        {
            e.ToTable("AuditLog");
            e.HasKey(a => a.Id);
            e.Property(a => a.UserEmail).HasMaxLength(200).IsRequired();
            e.Property(a => a.Action).HasMaxLength(60).IsRequired();
            e.Property(a => a.Detail).HasMaxLength(500).IsRequired();
            e.Property(a => a.Ip).HasMaxLength(60).IsRequired();
            e.HasIndex(a => a.At);
        });

        modelBuilder.Entity<UserStrategyPrefEntity>(e =>
        {
            e.ToTable("UserStrategyPrefs");
            e.HasKey(x => new { x.UserId, x.Strategy });
            e.Property(x => x.Strategy).HasConversion<string>().HasMaxLength(30);
        });
        modelBuilder.Entity<UserTradeSettingEntity>(e =>
        {
            e.ToTable("UserTradeSettings");
            e.HasKey(x => x.UserId);
            e.Property(x => x.DailyLossLimit).HasColumnType("decimal(18,2)");
            e.Property(x => x.TelegramChatId).HasMaxLength(64);
        });

        modelBuilder.Entity<BrokerAccountEntity>(e =>
        {
            e.ToTable("BrokerAccounts");
            e.HasKey(b => b.Id);
            e.Property(b => b.BrokerType).HasMaxLength(20).IsRequired();
            e.Property(b => b.Label).HasMaxLength(100).IsRequired();
            e.Property(b => b.ClientCode).HasMaxLength(50).IsRequired();
            e.Property(b => b.ApiKeyEnc).HasMaxLength(1000).IsRequired();
            e.Property(b => b.ApiSecretEnc).HasMaxLength(1000).IsRequired();
            e.Property(b => b.RedirectUri).HasMaxLength(300).IsRequired();
            e.Property(b => b.TokenEnc).HasMaxLength(4000).IsRequired();
            e.Property(b => b.LastMessage).HasMaxLength(300).IsRequired();
            e.HasIndex(b => b.UserId);
        });
    }
}