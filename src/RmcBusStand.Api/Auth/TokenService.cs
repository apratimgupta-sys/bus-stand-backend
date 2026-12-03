using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.JsonWebTokens;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Auth;

public sealed record TokenPair(string AccessToken, string RefreshToken, Role Role, DateTimeOffset ExpiresAt);

public sealed class TokenService
{
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);

    private readonly AppDbContext _db;
    private readonly IClock _clock;
    private readonly AuthOptions _options;

    public TokenService(AppDbContext db, IClock clock, IOptions<AuthOptions> options)
    {
        _db = db;
        _clock = clock;
        _options = options.Value;
    }

    public static SymmetricSecurityKey SigningKey(string jwtKey) => new(Encoding.UTF8.GetBytes(jwtKey));

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<TokenPair> IssueAsync(User user, string deviceId)
    {
        var now = _clock.UtcNow;
        var accessExpiry = now + AccessLifetime;

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim("sub", user.Id.ToString()),
                new Claim("name", user.Username),
                new Claim("role", user.Role.ToString()),
            }),
            NotBefore = now.UtcDateTime,
            IssuedAt = now.UtcDateTime,
            Expires = accessExpiry.UtcDateTime,
            SigningCredentials = new SigningCredentials(SigningKey(_options.JwtKey), SecurityAlgorithms.HmacSha256),
        };
        var accessToken = new JsonWebTokenHandler().CreateToken(descriptor);

        var refreshToken = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            TokenHash = HashToken(refreshToken),
            DeviceId = deviceId,
            CreatedAt = now,
            ExpiresAt = now + RefreshLifetime,
        });
        await _db.SaveChangesAsync();

        return new TokenPair(accessToken, refreshToken, user.Role, accessExpiry);
    }

    /// <summary>Revokes the presented refresh token and issues a new pair; null if the token is unusable.</summary>
    public async Task<TokenPair?> RotateAsync(string refreshToken)
    {
        var now = _clock.UtcNow;
        var hash = HashToken(refreshToken);

        var stored = await _db.RefreshTokens.Include(t => t.User)
            .SingleOrDefaultAsync(t => t.TokenHash == hash);
        if (stored is null || stored.RevokedAt is not null || stored.ExpiresAt <= now || !stored.User.IsActive)
            return null;

        // Conditional update so two concurrent refreshes cannot both win.
        var revoked = await _db.RefreshTokens
            .Where(t => t.Id == stored.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now));
        if (revoked == 0)
            return null;

        return await IssueAsync(stored.User, stored.DeviceId);
    }

    /// <summary>Revokes a refresh token that belongs to the given user. Unknown tokens are ignored.</summary>
    public async Task RevokeAsync(Guid userId, string refreshToken)
    {
        var hash = HashToken(refreshToken);
        var now = _clock.UtcNow;
        await _db.RefreshTokens
            .Where(t => t.TokenHash == hash && t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now));
    }

    public async Task RevokeAllForRoleAsync(Role role)
    {
        var now = _clock.UtcNow;
        await _db.RefreshTokens
            .Where(t => t.RevokedAt == null && t.User.Role == role)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now));
    }
}
