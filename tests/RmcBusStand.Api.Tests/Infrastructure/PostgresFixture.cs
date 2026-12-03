using Microsoft.EntityFrameworkCore;
using Npgsql;
using RmcBusStand.Api.Data;
using Testcontainers.PostgreSql;
using Xunit;

namespace RmcBusStand.Api.Tests.Infrastructure;

/// <summary>
/// Provides a PostgreSQL database for the test run.
/// If TEST_PG_CONNECTION is set, a uniquely named database is created on that server
/// and dropped on dispose. Otherwise a postgres:16 container is started with Testcontainers.
/// EF Core migrations are applied once the database exists.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string EnvVar = "TEST_PG_CONNECTION";

    private PostgreSqlContainer? _container;
    private string? _serverConnectionString;
    private string? _databaseName;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(external))
        {
            var builder = new NpgsqlConnectionStringBuilder(external);
            _databaseName = $"test_{Guid.NewGuid():N}";
            _serverConnectionString = WithDatabase(builder, "postgres");

            await using var connection = new NpgsqlConnection(_serverConnectionString);
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{_databaseName}\"", connection);
            await create.ExecuteNonQueryAsync();

            ConnectionString = WithDatabase(builder, _databaseName);
        }
        else
        {
            _container = new PostgreSqlBuilder("postgres:16").Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        AppDbContext.Configure(options, ConnectionString);
        return new AppDbContext(options.Options);
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            return;
        }

        if (_serverConnectionString is not null && _databaseName is not null)
        {
            await using var connection = new NpgsqlConnection(_serverConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static string WithDatabase(NpgsqlConnectionStringBuilder source, string database)
    {
        var copy = new NpgsqlConnectionStringBuilder(source.ConnectionString) { Database = database };
        return copy.ConnectionString;
    }
}
