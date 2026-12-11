using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Data;

[Collection(PostgresCollection.Name)]
public class SchemaTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 12, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;

    public SchemaTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task Bus_reg_key_is_unique()
    {
        var regKey = UniqueKey("JH01");
        await using (var db = _postgres.CreateDbContext())
        {
            db.Buses.Add(NewBus(regKey));
            await db.SaveChangesAsync();
        }

        await using (var db = _postgres.CreateDbContext())
        {
            db.Buses.Add(NewBus(regKey));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23505");
        }
    }

    [Fact]
    public async Task Officer_name_key_is_unique()
    {
        var nameKey = UniqueKey("rakesh kumar ");
        await using (var db = _postgres.CreateDbContext())
        {
            db.Officers.Add(NewOfficer(nameKey));
            await db.SaveChangesAsync();
        }

        await using (var db = _postgres.CreateDbContext())
        {
            db.Officers.Add(NewOfficer(nameKey));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23505");
        }
    }

    [Fact]
    public async Task Entry_rejects_negative_tickets_and_amount()
    {
        var bus = NewBus(UniqueKey("JH01"));
        var officer = NewOfficer(UniqueKey("officer "));
        await using (var db = _postgres.CreateDbContext())
        {
            db.Buses.Add(bus);
            db.Officers.Add(officer);
            await db.SaveChangesAsync();
        }

        await using (var db = _postgres.CreateDbContext())
        {
            db.Entries.Add(NewEntry(bus, officer, tickets: -1, amount: 10m));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23514");
        }

        await using (var db = _postgres.CreateDbContext())
        {
            db.Entries.Add(NewEntry(bus, officer, tickets: 1, amount: -0.01m));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23514");
        }
    }

    [Fact]
    public async Task Amount_round_trips_exactly()
    {
        var bus = NewBus(UniqueKey("JH01"));
        var officer = NewOfficer(UniqueKey("officer "));
        var entry = NewEntry(bus, officer, tickets: 42, amount: 12345.67m);
        await using (var db = _postgres.CreateDbContext())
        {
            db.Buses.Add(bus);
            db.Officers.Add(officer);
            db.Entries.Add(entry);
            await db.SaveChangesAsync();
        }

        await using (var db = _postgres.CreateDbContext())
        {
            var stored = await db.Entries.AsNoTracking().SingleAsync(e => e.Id == entry.Id);
            Assert.Equal(12345.67m, stored.Amount);
            Assert.Equal("12345.67", stored.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task Initial_migration_creates_entry_indexes()
    {
        await using var connection = new NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT tablename, indexname, indexdef FROM pg_indexes WHERE schemaname = 'public'", connection);
        var indexes = new List<(string Table, string Name, string Definition)>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexes.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        AssertIndex(indexes, "entries", "ix_entries_business_date", "(business_date)");
        AssertIndex(indexes, "entries", "ix_entries_bus_id_business_date", "(bus_id, business_date)");
        AssertIndex(indexes, "entries", "ix_entries_officer_id_business_date", "(officer_id, business_date)");
        AssertIndex(indexes, "entries", "ix_entries_business_date_bus_type_snapshot", "(business_date, bus_type_snapshot)");
        AssertIndex(indexes, "daily_bus_summary", "ix_daily_bus_summary_business_date_bus_type", "(business_date, bus_type)");
    }

    [Fact]
    public async Task Vehicle_pass_tables_exist_with_unique_indexes()
    {
        await using var connection = new NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT tablename FROM pg_tables WHERE schemaname = 'public'", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        foreach (var t in new[] { "vehicle_types", "vehicle_fees", "vehicles", "vehicle_aliases", "vehicle_passes", "shift_deposits" })
            Assert.Contains(t, tables);

        var indexes = new List<(string Table, string Name, string Definition)>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT tablename, indexname, indexdef FROM pg_indexes WHERE schemaname = 'public'", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                indexes.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));

        var regKey = Assert.Single(indexes, i => i.Name == "ix_vehicles_reg_key");
        Assert.Contains("UNIQUE", regKey.Definition);
        Assert.EndsWith("(reg_key)", regKey.Definition);
        var deposit = Assert.Single(indexes, i => i.Name == "ix_shift_deposits_business_date_shift");
        Assert.Contains("UNIQUE", deposit.Definition);
        Assert.EndsWith("(business_date, shift)", deposit.Definition);
        AssertIndex(indexes, "vehicle_passes", "ix_vehicle_passes_business_date", "(business_date)");
    }

    [Fact]
    public async Task Vehicle_reg_key_is_unique()
    {
        var typeId = await FirstVehicleTypeIdAsync();
        var key = UniqueKey("JH05");
        await using (var db = _postgres.CreateDbContext())
        {
            db.Vehicles.Add(NewVehicle(key, typeId));
            await db.SaveChangesAsync();
        }
        await using (var db = _postgres.CreateDbContext())
        {
            db.Vehicles.Add(NewVehicle(key, typeId));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23505");
        }
    }

    [Fact]
    public async Task Shift_deposit_is_unique_per_date_and_shift()
    {
        var date = new DateOnly(2027, 3, Random.Shared.Next(1, 28));
        await using (var db = _postgres.CreateDbContext())
        {
            db.ShiftDeposits.Add(NewDeposit(date, Shift.Morning));
            db.ShiftDeposits.Add(NewDeposit(date, Shift.Evening));
            await db.SaveChangesAsync();
        }
        await using (var db = _postgres.CreateDbContext())
        {
            db.ShiftDeposits.Add(NewDeposit(date, Shift.Morning));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            AssertSqlState(ex, "23505");
        }
    }

    [Fact]
    public async Task Deposit_amount_round_trips_exactly()
    {
        var date = new DateOnly(2027, 4, Random.Shared.Next(1, 28));
        var deposit = NewDeposit(date, Shift.Evening);
        deposit.Amount = 12345.67m;
        deposit.ExpectedAtRecording = 0.05m;
        await using (var db = _postgres.CreateDbContext())
        {
            db.ShiftDeposits.Add(deposit);
            await db.SaveChangesAsync();
        }
        await using (var db = _postgres.CreateDbContext())
        {
            var stored = await db.ShiftDeposits.AsNoTracking().SingleAsync(d => d.Id == deposit.Id);
            Assert.Equal(12345.67m, stored.Amount);
            Assert.Equal(0.05m, stored.ExpectedAtRecording);
            Assert.Equal(Shift.Evening, stored.Shift);
        }
    }

    [Fact]
    public async Task Seed_has_six_vehicle_types_with_starting_fees()
    {
        await using var db = _postgres.CreateDbContext();
        var types = await db.VehicleTypes.AsNoTracking().Where(t => VehicleSeed.TypeIds.Contains(t.Id)).OrderBy(t => t.SortOrder).ToListAsync();
        Assert.Equal(
            ["Bus (intrastate)", "Bus (interstate)", "Car", "Goods vehicle", "Tempo", "Bike"],
            types.Select(t => t.Name).ToArray());
        Assert.All(types, t => Assert.True(t.IsActive));
        Assert.Equal(6, types.Select(t => t.SortOrder).Distinct().Count());

        var fees = await db.VehicleFees.AsNoTracking().Where(f => VehicleSeed.TypeIds.Contains(f.VehicleTypeId)).ToListAsync();
        Assert.Equal(6, fees.Count);
        Assert.All(fees, f => Assert.Equal(new DateOnly(2000, 1, 1), f.EffectiveFrom));
        decimal FeeOf(string name) => fees.Single(f => f.VehicleTypeId == types.Single(t => t.Name == name).Id).Fee;
        Assert.Equal(150m, FeeOf("Bus (intrastate)"));
        Assert.Equal(150m, FeeOf("Bus (interstate)"));
        Assert.Equal(50m, FeeOf("Car"));
        Assert.Equal(50m, FeeOf("Goods vehicle"));
        Assert.Equal(20m, FeeOf("Tempo"));
        Assert.Equal(20m, FeeOf("Bike"));
    }

    [Fact]
    public async Task Backfill_assigns_shifts_to_existing_entries()
    {
        // A database migrated to the last pre-pass migration, with entries, then migrated forward.
        var server = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString);
        var name = $"test_backfill_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(_postgres.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        var cs = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString) { Database = name }.ConnectionString;
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>();
            AppDbContext.Configure(options, cs);
            await using var db = new AppDbContext(options.Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261203112856_AddRefreshTokenReplacedBy");

            var busId = Guid.NewGuid();
            var officerId = Guid.NewGuid();
            await using (var c = new NpgsqlConnection(cs))
            {
                await c.OpenAsync();
                await Exec(c, $"INSERT INTO buses (id, reg_no, reg_key, bus_type, is_active, created_device_id, created_at, updated_at) VALUES ('{busId}', 'JH01X', 'JH01X', 1, true, 'd', now(), now())");
                await Exec(c, $"INSERT INTO officers (id, name, name_key, is_active, created_device_id, created_at, updated_at) VALUES ('{officerId}', 'O', 'o', true, 'd', now(), now())");
                async Task Insert(string label, string deviceUtc, string serverUtc, bool suspect, string businessDate = "2026-12-03") =>
                    await Exec(c, $@"INSERT INTO entries (id, bus_id, officer_id, reg_no_snapshot, bus_type_snapshot, officer_name_snapshot, tickets, amount, business_date, device_created_at, server_received_at, device_id, clock_suspect, is_voided, updated_at)
                        VALUES ('{Guid.NewGuid()}', '{busId}', '{officerId}', '{label}', 1, 'O', 1, 10, '{businessDate}', '{deviceUtc}', '{serverUtc}', '{label}', {suspect}, false, now())");
                // device 07:29:59Z = 12:59:59 IST -> morning; 07:30:00Z -> evening
                await Insert("trusted-morning", "2026-12-03 07:29:59+00", "2026-12-03 09:00:00+00", false);
                await Insert("trusted-evening", "2026-12-03 07:30:00+00", "2026-12-03 07:00:00+00", false);
                // suspect, device clock ahead: device says evening but server time (21:30Z = 03:00 IST) is morning
                await Insert("suspect-uses-server-morning", "2026-12-03 10:00:00+00", "2026-12-02 21:30:00+00", true);
                // suspect, reset clock (device date is not the business date): server time 18:00Z = 23:30 IST -> evening
                await Insert("suspect-uses-server-evening", "2025-06-01 03:00:00+00", "2026-12-03 18:00:00+00", true);
                // suspect only for being >72h late: the device date was kept, so the device time decides.
                // device 04:30Z = 10:00 IST on 29 Nov (morning); server 09:30Z = 15:00 IST on 3 Dec (evening)
                await Insert("late-uses-device-morning", "2026-11-29 04:30:00+00", "2026-12-03 09:30:00+00", true, "2026-11-29");
            }

            await migrator.MigrateAsync();

            // The old API (which does not know the column) may still insert during a deploy: the default covers it.
            await using (var old = new NpgsqlConnection(cs))
            {
                await old.OpenAsync();
                await Exec(old, $@"INSERT INTO entries (id, bus_id, officer_id, reg_no_snapshot, bus_type_snapshot, officer_name_snapshot, tickets, amount, business_date, device_created_at, server_received_at, device_id, clock_suspect, is_voided, updated_at)
                    VALUES ('{Guid.NewGuid()}', '{busId}', '{officerId}', 'old-api-insert', 1, 'O', 1, 10, '2026-12-03', '2026-12-03 10:00:00+00', '2026-12-03 10:00:00+00', 'd', false, false, now())");
            }

            await using var c2 = new NpgsqlConnection(cs);
            await c2.OpenAsync();
            await using var q = new NpgsqlCommand("SELECT reg_no_snapshot, shift FROM entries", c2);
            var got = new Dictionary<string, short>();
            await using (var r = await q.ExecuteReaderAsync())
                while (await r.ReadAsync())
                    got[r.GetString(0)] = r.GetInt16(1);
            Assert.Equal(1, got["trusted-morning"]);
            Assert.Equal(2, got["trusted-evening"]);
            Assert.Equal(1, got["suspect-uses-server-morning"]);
            Assert.Equal(2, got["suspect-uses-server-evening"]);
            Assert.Equal(1, got["late-uses-device-morning"]);
            Assert.Equal(1, got["old-api-insert"]);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(_postgres.ConnectionString);
            await admin.OpenAsync();
            await Exec(admin, $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    private static async Task Exec(NpgsqlConnection c, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> FirstVehicleTypeIdAsync()
    {
        await using var db = _postgres.CreateDbContext();
        return await db.VehicleTypes.AsNoTracking().Select(t => t.Id).FirstAsync();
    }

    private static Vehicle NewVehicle(string key, Guid typeId) => new()
    {
        Id = Guid.CreateVersion7(),
        RegNo = key,
        RegKey = key,
        VehicleTypeId = typeId,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static ShiftDeposit NewDeposit(DateOnly date, Shift shift) => new()
    {
        Id = Guid.CreateVersion7(),
        BusinessDate = date,
        Shift = shift,
        Amount = 100m,
        ExpectedAtRecording = 100m,
        RecordedByUserId = Guid.NewGuid(),
        RecordedAt = Now,
        UpdatedAt = Now,
    };

    private static void AssertIndex(
        List<(string Table, string Name, string Definition)> indexes, string table, string name, string columns)
    {
        var index = Assert.Single(indexes, i => i.Name == name);
        Assert.Equal(table, index.Table);
        Assert.EndsWith(columns, index.Definition);
    }

    private static void AssertSqlState(DbUpdateException ex, string sqlState)
    {
        var pg = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal(sqlState, pg.SqlState);
    }

    private static string UniqueKey(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private static Bus NewBus(string regKey) => new()
    {
        Id = Guid.CreateVersion7(),
        RegNo = regKey,
        RegKey = regKey,
        BusType = BusType.Interstate,
        CreatedDeviceId = "device-1",
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static Officer NewOfficer(string nameKey) => new()
    {
        Id = Guid.CreateVersion7(),
        Name = nameKey,
        NameKey = nameKey,
        CreatedDeviceId = "device-1",
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static Entry NewEntry(Bus bus, Officer officer, int tickets, decimal amount) => new()
    {
        Id = Guid.CreateVersion7(),
        BusId = bus.Id,
        OfficerId = officer.Id,
        RegNoSnapshot = bus.RegNo,
        BusTypeSnapshot = bus.BusType,
        OfficerNameSnapshot = officer.Name,
        Tickets = tickets,
        Amount = amount,
        BusinessDate = new DateOnly(2026, 12, 3),
        DeviceCreatedAt = Now,
        ServerReceivedAt = Now,
        DeviceId = "device-1",
        UpdatedAt = Now,
    };
}
