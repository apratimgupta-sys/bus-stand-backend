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

    /// <summary>How long after its rotation the previous refresh token is still honoured (a lost response).</summary>
    public static readonly TimeSpan ReuseGrace = TimeSpan.FromSeconds(60);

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

    public Task<TokenPair> IssueAsync(User user, string deviceId) => IssueAsync(user, deviceId, Guid.CreateVersion7());

    private async Task<TokenPair> IssueAsync(User user, string deviceId, Guid refreshTokenId)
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
            Id = refreshTokenId,
            UserId = user.Id,
            TokenHash = HashToken(refreshToken),
            DeviceId = deviceId,
            CreatedAt = now,
            ExpiresAt = now + RefreshLifetime,
        });
        await _db.SaveChangesAsync();

        return new TokenPair(accessToken, refreshToken, user.Role, accessExpiry);
    }

    /// <summary>
    /// Revokes the presented refresh token and issues a new pair; null if the token is unusable.
    /// One exception to strict rotation: the immediately previous token (rotated at most
    /// <see cref="ReuseGrace"/> ago, its successor still current) rotates that successor instead,
    /// so a phone that lost the refresh response is not logged out. Tokens revoked by logout or a
    /// password change have no successor and get no grace.
    /// </summary>
    public async Task<TokenPair?> RotateAsync(string refreshToken)
    {
        var now = _clock.UtcNow;
        var hash = HashToken(refreshToken);

        var stored = await _db.RefreshTokens.Include(t => t.User)
            .SingleOrDefaultAsync(t => t.TokenHash == hash);
        if (stored is null || stored.ExpiresAt <= now || !stored.User.IsActive)
            return null;
        if (stored.RevokedAt is null)
            return await RotateCurrentAsync(stored, now);

        if (stored.ReplacedById is not { } successorId || now - stored.RevokedAt.Value > ReuseGrace)
            return null;
        var successor = await _db.RefreshTokens.Include(t => t.User).SingleOrDefaultAsync(t => t.Id == successorId);
        if (successor is null || successor.RevokedAt is not null || successor.ExpiresAt <= now)
            return null;
        return await RotateCurrentAsync(successor, now);
    }

    private async Task<TokenPair?> RotateCurrentAsync(RefreshToken current, DateTimeOffset now)
    {
        // Conditional update so two concurrent refreshes cannot both win.
        var nextId = Guid.CreateVersion7();
        var revoked = await _db.RefreshTokens
            .Where(t => t.Id == current.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now).SetProperty(t => t.ReplacedById, nextId));
        if (revoked == 0)
            return null;

        return await IssueAsync(current.User, current.DeviceId, nextId);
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
