using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Auth;

public sealed record LoginRequest(string? Username, string? Password, string? DeviceId);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record AuthResponse(string AccessToken, string RefreshToken, string Role, DateTimeOffset ExpiresAt);

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private static readonly User DummyUser = new();
    private static readonly string DummyHash =
        new PasswordHasher<User>().HashPassword(DummyUser, "dummy-password-for-timing");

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
        if (request.DeviceId.Length > Limits.DeviceId)
            return ApiProblem.Result(400, "VALIDATION", $"deviceId may be at most {Limits.DeviceId} characters.");

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var reservation = _limiter.TryReserve(request.Username, ip);
        if (reservation is null)
            return ApiProblem.Result(429, "RATE_LIMITED", "Too many failed logins. Try again in a minute.");

        var user = await _db.Users.SingleOrDefaultAsync(u => u.Username == request.Username);

        // Always run one password verification (against a dummy hash when the user is
        // missing) so unknown, inactive and known users cost the same.
        var hasher = new PasswordHasher<User>();
        var result = user is null
            ? hasher.VerifyHashedPassword(DummyUser, DummyHash, request.Password)
            : hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
        if (user is not { IsActive: true } || result == PasswordVerificationResult.Failed)
            return ApiProblem.Result(401, "UNAUTHORIZED", "Invalid username or password.");

        _limiter.Release(reservation);
        return Ok(ToResponse(await _tokens.IssueAsync(user, request.DeviceId)));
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
