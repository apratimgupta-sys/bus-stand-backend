using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Auth;

public sealed record LoginRequest(string? Username, string? Password, string? DeviceId);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record AuthResponse(string AccessToken, string RefreshToken, string Role, DateTimeOffset ExpiresAt);

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly TokenService _tokens;
    private readonly LoginRateLimiter _limiter;

    public AuthController(AppDbContext db, TokenService tokens, LoginRateLimiter limiter)
    {
        _db = db;
        _tokens = tokens;
        _limiter = limiter;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password)
            || string.IsNullOrWhiteSpace(request.DeviceId))
            return ApiProblem.Result(400, "VALIDATION", "username, password and deviceId are required.");

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_limiter.IsBlocked(request.Username, ip))
            return ApiProblem.Result(429, "RATE_LIMITED", "Too many failed logins. Try again in a minute.");

        var user = await _db.Users.SingleOrDefaultAsync(u => u.Username == request.Username);
        var verified = user is { IsActive: true }
            && new PasswordHasher<User>().VerifyHashedPassword(user, user.PasswordHash, request.Password)
                != PasswordVerificationResult.Failed;
        if (!verified)
        {
            _limiter.RecordFailure(request.Username, ip);
            return ApiProblem.Result(401, "UNAUTHORIZED", "Invalid username or password.");
        }

        return Ok(ToResponse(await _tokens.IssueAsync(user!, request.DeviceId)));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return ApiProblem.Result(400, "VALIDATION", "refreshToken is required.");

        var pair = await _tokens.RotateAsync(request.RefreshToken);
        return pair is null
            ? ApiProblem.Result(401, "UNAUTHORIZED", "Refresh token is invalid or expired.")
            : Ok(ToResponse(pair));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return ApiProblem.Result(400, "VALIDATION", "refreshToken is required.");

        var userId = Guid.Parse(User.FindFirstValue("sub")!);
        await _tokens.RevokeAsync(userId, request.RefreshToken);
        return NoContent();
    }

    private static AuthResponse ToResponse(TokenPair p) =>
        new(p.AccessToken, p.RefreshToken, p.Role.ToString(), p.ExpiresAt);
}
