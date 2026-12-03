using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Auth;

/// <summary>
/// Ensures the one Officer and one Admin user exist. Never overwrites an existing user. Runs at
/// startup and stops it with a clear message when the settings are unusable or the database has
/// not been migrated.
/// </summary>
public sealed class UserSeeder
{
    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuthOptions _options;

    public UserSeeder(AppDbContext db, IClock clock, IOptions<AuthOptions> options)
    {
        _db = db;
        _clock = clock;
        _options = options.Value;
    }

    public async Task SeedAsync(CancellationToken ct = default)
    {
        if (string.Equals(_options.OfficerUsername.Trim(), _options.AdminUsername.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_options.OfficerUsername))
            throw new InvalidOperationException(
                "Auth__OfficerUsername and Auth__AdminUsername must differ; with one name only one user would be created.");

        try
        {
            await EnsureAsync(Role.Officer, _options.OfficerUsername, _options.OfficerPassword, ct);
            await EnsureAsync(Role.Admin, _options.AdminUsername, _options.AdminPassword, ct);
        }
        catch (Exception ex) when (FindPostgres(ex)?.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidCatalogName)
        {
            throw new InvalidOperationException(
                "Database not migrated: run the migration bundle (see backend/README.md) before starting the API; it creates the database if needed.", ex);
        }
    }

    private static PostgresException? FindPostgres(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PostgresException pg)
                return pg;
        return null;
    }

    private async Task EnsureAsync(Role role, string username, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException($"Auth settings for the {role} user are missing.");

        if (await _db.Users.AnyAsync(u => u.Username == username || u.Role == role, ct))
            return;

        var user = new User
        {
            Id = Guid.CreateVersion7(),
            Username = username,
            Role = role,
            IsActive = true,
            CreatedAt = _clock.UtcNow,
        };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, password);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);
    }
}

public sealed class UserSeederHostedService : IHostedService
{
    private readonly IServiceProvider _services;

    public UserSeederHostedService(IServiceProvider services) => _services = services;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UserSeeder>().SeedAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
