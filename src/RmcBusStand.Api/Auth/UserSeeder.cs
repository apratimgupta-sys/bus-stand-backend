using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Auth;

/// <summary>Ensures the one Officer and one Admin user exist. Never overwrites an existing user.</summary>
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
        await EnsureAsync(Role.Officer, _options.OfficerUsername, _options.OfficerPassword, ct);
        await EnsureAsync(Role.Admin, _options.AdminUsername, _options.AdminPassword, ct);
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
