using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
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
