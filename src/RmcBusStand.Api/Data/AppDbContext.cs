using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Bus> Buses => Set<Bus>();
    public DbSet<BusAlias> BusAliases => Set<BusAlias>();
    public DbSet<Officer> Officers => Set<Officer>();
    public DbSet<OfficerAlias> OfficerAliases => Set<OfficerAlias>();
    public DbSet<Entry> Entries => Set<Entry>();
    public DbSet<DailyBusSummary> DailyBusSummaries => Set<DailyBusSummary>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<RejectedItem> RejectedItems => Set<RejectedItem>();
    public DbSet<AppliedOp> AppliedOps => Set<AppliedOp>();
    public DbSet<VehicleType> VehicleTypes => Set<VehicleType>();
    public DbSet<VehicleFee> VehicleFees => Set<VehicleFee>();
    public DbSet<Vehicle> Vehicles => Set<Vehicle>();
    public DbSet<VehicleAlias> VehicleAliases => Set<VehicleAlias>();
    public DbSet<VehiclePass> VehiclePasses => Set<VehiclePass>();
    public DbSet<ShiftDeposit> ShiftDeposits => Set<ShiftDeposit>();

    /// <summary>
    /// The one place provider and naming options are set; shared by Program,
    /// the design-time factory and the test fixture.
    /// </summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, string? connectionString) =>
        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureAuth(modelBuilder);
        ConfigureMasters(modelBuilder);
        ConfigureEntries(modelBuilder);
        ConfigureDailyBusSummary(modelBuilder);
        ConfigureAuditLog(modelBuilder);
        ConfigureRejectedItems(modelBuilder);
        ConfigureAppliedOps(modelBuilder);
        ConfigureVehiclePass(modelBuilder);
    }

    private static void ConfigureAuth(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(b =>
        {
            b.ToTable("users", t => t.HasCheckConstraint("ck_users_role", "role IN ('Officer', 'Admin')"));
            b.HasKey(x => x.Id);
            b.Property(x => x.Role).HasConversion<string>();
            b.HasIndex(x => x.Username).IsUnique().HasDatabaseName("ix_users_username");
        });

        modelBuilder.Entity<RefreshToken>(b =>
        {
            b.ToTable("refresh_tokens");
            b.HasKey(x => x.Id);
            b.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("ix_refresh_tokens_token_hash");
            b.HasIndex(x => x.UserId).HasDatabaseName("ix_refresh_tokens_user_id");
        });
    }

    private static void ConfigureMasters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Bus>(b =>
        {
            b.ToTable("buses", t => t.HasCheckConstraint("ck_buses_bus_type", "bus_type IN (1, 2)"));
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.BusType).HasConversion<short>();
            b.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();
            b.HasIndex(x => x.RegKey).IsUnique().HasDatabaseName("ix_buses_reg_key");
        });

        modelBuilder.Entity<BusAlias>(b =>
        {
            b.ToTable("bus_aliases");
            b.HasKey(x => x.AliasId);
            b.Property(x => x.AliasId).ValueGeneratedNever();
            b.HasOne(x => x.Bus).WithMany().HasForeignKey(x => x.BusId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.BusId).HasDatabaseName("ix_bus_aliases_bus_id");
        });

        modelBuilder.Entity<Officer>(b =>
        {
            b.ToTable("officers");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();
            b.HasIndex(x => x.NameKey).IsUnique().HasDatabaseName("ix_officers_name_key");
        });

        modelBuilder.Entity<OfficerAlias>(b =>
        {
            b.ToTable("officer_aliases");
            b.HasKey(x => x.AliasId);
            b.Property(x => x.AliasId).ValueGeneratedNever();
            b.HasOne(x => x.Officer).WithMany().HasForeignKey(x => x.OfficerId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.OfficerId).HasDatabaseName("ix_officer_aliases_officer_id");
        });
    }

    private static void ConfigureEntries(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Entry>(b =>
        {
            b.ToTable("entries", t =>
            {
                t.HasCheckConstraint("ck_entries_tickets", "tickets >= 0");
                t.HasCheckConstraint("ck_entries_amount", "amount >= 0");
                t.HasCheckConstraint("ck_entries_shift", "shift IN (1, 2)");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.BusTypeSnapshot).HasConversion<short>();
            b.Property(x => x.Amount).HasPrecision(12, 2);
            // DEFAULT 1 (Morning) only covers inserts by an older API during a deploy; EF always writes the value.
            b.Property(x => x.Shift).HasConversion<short>().HasDefaultValue(Shift.Morning).ValueGeneratedNever();
            b.Property(x => x.ClockSuspect).HasDefaultValue(false).ValueGeneratedNever();
            b.Property(x => x.IsVoided).HasDefaultValue(false).ValueGeneratedNever();

            b.HasOne(x => x.Bus).WithMany().HasForeignKey(x => x.BusId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Officer).WithMany().HasForeignKey(x => x.OfficerId).OnDelete(DeleteBehavior.Restrict);

            b.HasIndex(x => x.BusinessDate).HasDatabaseName("ix_entries_business_date");
            b.HasIndex(x => new { x.BusId, x.BusinessDate }).HasDatabaseName("ix_entries_bus_id_business_date");
            b.HasIndex(x => new { x.OfficerId, x.BusinessDate }).HasDatabaseName("ix_entries_officer_id_business_date");
            b.HasIndex(x => new { x.BusinessDate, x.BusTypeSnapshot })
                .HasDatabaseName("ix_entries_business_date_bus_type_snapshot");
        });
    }

    private static void ConfigureDailyBusSummary(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DailyBusSummary>(b =>
        {
            b.ToTable("daily_bus_summary");
            b.HasKey(x => new { x.BusinessDate, x.BusId });
            b.Property(x => x.BusType).HasConversion<short>();
            b.Property(x => x.AmountTotal).HasPrecision(14, 2);
            b.HasIndex(x => new { x.BusinessDate, x.BusType })
                .HasDatabaseName("ix_daily_bus_summary_business_date_bus_type");
        });
    }

    private static void ConfigureAuditLog(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AuditLog>(b =>
        {
            b.ToTable("audit_log");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).UseSerialColumn();
            b.Property(x => x.OldValues).HasColumnType("jsonb");
            b.Property(x => x.NewValues).HasColumnType("jsonb");
            b.HasIndex(x => new { x.Entity, x.EntityId }).HasDatabaseName("ix_audit_log_entity_entity_id");
            b.HasIndex(x => x.At).HasDatabaseName("ix_audit_log_at");
        });
    }

    private static void ConfigureRejectedItems(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RejectedItem>(b =>
        {
            b.ToTable("rejected_items");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).UseSerialColumn();
            b.Property(x => x.Payload).HasColumnType("jsonb");
            b.HasIndex(x => x.At).HasDatabaseName("ix_rejected_items_at");
            b.HasIndex(x => x.ItemId).HasDatabaseName("ix_rejected_items_item_id");
        });
    }

    private static void ConfigureAppliedOps(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppliedOp>(b =>
        {
            b.ToTable("applied_ops", t =>
            {
                t.HasCheckConstraint("ck_applied_ops_kind", "kind IN ('update', 'void')");
                t.HasCheckConstraint("ck_applied_ops_target", "(entry_id IS NULL) <> (pass_id IS NULL)");
            });
            b.HasKey(x => x.OpId);
            b.Property(x => x.OpId).ValueGeneratedNever();
            b.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<VehiclePass>().WithMany().HasForeignKey(x => x.PassId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.EntryId).HasDatabaseName("ix_applied_ops_entry_id");
            b.HasIndex(x => x.PassId).HasDatabaseName("ix_applied_ops_pass_id");
        });
    }

    private static void ConfigureVehiclePass(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<VehicleType>(b =>
        {
            b.ToTable("vehicle_types");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Name).HasMaxLength(60);
            b.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();
            b.HasData(VehicleSeed.Types.Select(t => new VehicleType
            {
                Id = t.Id,
                Name = t.Name,
                SortOrder = t.SortOrder,
                IsActive = true,
                CreatedAt = VehicleSeed.SeededAt,
            }));
        });

        modelBuilder.Entity<VehicleFee>(b =>
        {
            b.ToTable("vehicle_fees", t => t.HasCheckConstraint("ck_vehicle_fees_fee", "fee >= 0"));
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Fee).HasPrecision(12, 2);
            b.Property(x => x.ChangedByRole).HasMaxLength(20);
            b.HasOne(x => x.VehicleType).WithMany().HasForeignKey(x => x.VehicleTypeId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.VehicleTypeId, x.EffectiveFrom }).HasDatabaseName("ix_vehicle_fees_vehicle_type_id_effective_from");
            b.HasData(VehicleSeed.Types.Select(t => new VehicleFee
            {
                Id = t.FeeId,
                VehicleTypeId = t.Id,
                Fee = t.Fee,
                EffectiveFrom = VehicleSeed.FeeEffectiveFrom,
                ChangedByRole = "System",
                Reason = "Initial fee",
                CreatedAt = VehicleSeed.SeededAt,
            }));
        });

        modelBuilder.Entity<Vehicle>(b =>
        {
            b.ToTable("vehicles");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();
            b.HasOne(x => x.VehicleType).WithMany().HasForeignKey(x => x.VehicleTypeId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.RegKey).IsUnique().HasDatabaseName("ix_vehicles_reg_key");
        });

        modelBuilder.Entity<VehicleAlias>(b =>
        {
            b.ToTable("vehicle_aliases");
            b.HasKey(x => x.AliasId);
            b.Property(x => x.AliasId).ValueGeneratedNever();
            b.HasOne(x => x.Canonical).WithMany().HasForeignKey(x => x.CanonicalId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.CanonicalId).HasDatabaseName("ix_vehicle_aliases_canonical_id");
        });

        modelBuilder.Entity<VehiclePass>(b =>
        {
            b.ToTable("vehicle_passes", t =>
            {
                t.HasCheckConstraint("ck_vehicle_passes_fee", "fee >= 0");
                t.HasCheckConstraint("ck_vehicle_passes_shift", "shift IN (1, 2)");
                // A pass without a registration has neither the vehicle nor its snapshot.
                t.HasCheckConstraint("ck_vehicle_passes_reg_with_vehicle", "(vehicle_id IS NULL) = (reg_no_snapshot IS NULL)");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Fee).HasPrecision(12, 2);
            b.Property(x => x.Shift).HasConversion<short>();
            b.Property(x => x.FeeDiffers).HasDefaultValue(false).ValueGeneratedNever();
            b.Property(x => x.ClockSuspect).HasDefaultValue(false).ValueGeneratedNever();
            b.Property(x => x.IsVoided).HasDefaultValue(false).ValueGeneratedNever();
            b.HasOne(x => x.Vehicle).WithMany().HasForeignKey(x => x.VehicleId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.VehicleType).WithMany().HasForeignKey(x => x.VehicleTypeId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Officer).WithMany().HasForeignKey(x => x.OfficerId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.BusinessDate).HasDatabaseName("ix_vehicle_passes_business_date");
            b.HasIndex(x => new { x.VehicleId, x.BusinessDate }).HasDatabaseName("ix_vehicle_passes_vehicle_id_business_date");
            // Dashboard: the issue counts and latest issues read only voided / fee-differs passes (about 3%) ...
            b.HasIndex([nameof(VehiclePass.BusinessDate)], "ix_vehicle_passes_issues")
                .HasFilter("is_voided OR fee_differs").IncludeProperties(x => new { x.IsVoided, x.FeeDiffers })
                .HasDatabaseName("ix_vehicle_passes_issues");
            // ... and the per-(date, shift) live pass totals (previous period, shift summaries) come from an index-only scan.
            b.HasIndex([nameof(VehiclePass.BusinessDate), nameof(VehiclePass.Shift)], "ix_vehicle_passes_live_business_date_shift")
                .HasFilter("NOT is_voided").IncludeProperties(x => x.Fee).HasDatabaseName("ix_vehicle_passes_live_business_date_shift");
        });

        modelBuilder.Entity<ShiftDeposit>(b =>
        {
            b.ToTable("shift_deposits", t =>
            {
                t.HasCheckConstraint("ck_shift_deposits_amount", "amount >= 0");
                t.HasCheckConstraint("ck_shift_deposits_shift", "shift IN (1, 2)");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Shift).HasConversion<short>();
            b.Property(x => x.Amount).HasPrecision(12, 2);
            b.Property(x => x.ExpectedAtRecording).HasPrecision(12, 2);
            b.HasIndex(x => new { x.BusinessDate, x.Shift }).IsUnique().HasDatabaseName("ix_shift_deposits_business_date_shift");
        });
    }
}
