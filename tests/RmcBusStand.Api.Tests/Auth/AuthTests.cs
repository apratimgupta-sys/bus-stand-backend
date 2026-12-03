using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RmcBusStand.Api.Auth;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Auth;

[Collection(PostgresCollection.Name)]
public class AuthTests : IDisposable
{
    private sealed record Tokens(string AccessToken, string RefreshToken, string Role, DateTimeOffset ExpiresAt);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public AuthTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _factory = new ApiFactory(postgres.ConnectionString);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> LoginAsync(string username, string password, string deviceId = "device-1") =>
        _client.PostAsJsonAsync("/api/auth/login", new { username, password, deviceId });

    private async Task<Tokens> LoginOkAsync(string username, string password, string deviceId = "device-1")
    {
        var response = await LoginAsync(username, password, deviceId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tokens>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }

    private Task<HttpResponseMessage> GetAsync(string path, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return _client.SendAsync(request);
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString();
    }

    [Fact]
    public async Task Officer_login_returns_tokens_and_role_Officer()
    {
        var tokens = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword);

        Assert.Equal("Officer", tokens.Role);
        Assert.False(string.IsNullOrWhiteSpace(tokens.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(tokens.RefreshToken));
        Assert.Equal(_factory.Clock.UtcNow.AddMinutes(30), tokens.ExpiresAt);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/test/officer-only", tokens.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Wrong_password_returns_401_UNAUTHORIZED()
    {
        var response = await LoginAsync(TestAuth.OfficerUsername, "nope");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("UNAUTHORIZED", await CodeOf(response));
    }

    [Fact]
    public async Task Missing_fields_return_400_VALIDATION()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { username = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeOf(response));
    }

    [Fact]
    public async Task DeviceId_longer_than_64_returns_400_VALIDATION()
    {
        var response = await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, new string('d', 65));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeOf(response));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, new string('d', 64))).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_and_old_refresh_token_is_rejected()
    {
        var first = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "rotate-device");

        var refreshed = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = first.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var second = (await refreshed.Content.ReadFromJsonAsync<Tokens>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);

        // Past the 60 s grace window the old token is dead.
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddSeconds(61);
        var reuse = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = first.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        Assert.Equal("UNAUTHORIZED", await CodeOf(reuse));

        await using var db = _postgres.CreateDbContext();
        var old = await db.RefreshTokens.SingleAsync(t => t.TokenHash == TokenService.HashToken(first.RefreshToken));
        Assert.NotNull(old.RevokedAt);
        var current = await db.RefreshTokens.SingleAsync(t => t.TokenHash == TokenService.HashToken(second.RefreshToken));
        Assert.Null(current.RevokedAt);
        Assert.Equal(_factory.Clock.UtcNow.AddSeconds(-61).AddDays(30), current.ExpiresAt);
    }

    private async Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });

    private static async Task<Tokens> TokensOf(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tokens>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }

    [Fact]
    public async Task Previous_refresh_token_within_60_s_returns_the_successor_of_the_current_pair()
    {
        var t1 = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "grace-device");
        var t2 = await TokensOf(await RefreshAsync(t1.RefreshToken)); // the phone never saw this response
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddSeconds(60);

        var t3 = await TokensOf(await RefreshAsync(t1.RefreshToken));

        Assert.NotEqual(t2.RefreshToken, t3.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/test/officer-only", t3.AccessToken)).StatusCode);
        await using (var db = _postgres.CreateDbContext())
        {
            var second = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == TokenService.HashToken(t2.RefreshToken));
            var third = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == TokenService.HashToken(t3.RefreshToken));
            Assert.Equal((_factory.Clock.UtcNow, third.Id), (second.RevokedAt, second.ReplacedById));
            Assert.Equal(("grace-device", null), (third.DeviceId, third.RevokedAt));
        }

        // t1 was the token before t2, which is now spent: t1 is no longer the previous token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(t1.RefreshToken)).StatusCode);
        // Rotation of the current token is unchanged.
        await TokensOf(await RefreshAsync(t3.RefreshToken));
    }

    [Fact]
    public async Task Previous_refresh_token_after_61_s_or_after_logout_is_rejected()
    {
        var late = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "grace-late");
        await TokensOf(await RefreshAsync(late.RefreshToken));
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddSeconds(61);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(late.RefreshToken)).StatusCode);

        // The successor was revoked by logout, so there is no current pair to continue.
        var t1 = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "grace-logout");
        var t2 = await TokensOf(await RefreshAsync(t1.RefreshToken));
        var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout") { Content = JsonContent.Create(new { refreshToken = t2.RefreshToken }) };
        logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t2.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(logout)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(t1.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(t2.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Expired_refresh_token_is_rejected()
    {
        var tokens = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "expiry-device");
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddDays(31);

        var response = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokens.RefreshToken });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Access_token_expires_after_30_minutes()
    {
        var tokens = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "ttl-device");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/test/officer-only", tokens.AccessToken)).StatusCode);

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(31);

        var response = await GetAsync("/test/officer-only", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("UNAUTHORIZED", await CodeOf(response));
    }

    [Fact]
    public async Task Logout_revokes_refresh_token()
    {
        var tokens = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "logout-device");

        var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout")
        {
            Content = JsonContent.Create(new { refreshToken = tokens.RefreshToken }),
        };
        logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(logout)).StatusCode);

        var refresh = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task Logout_without_access_token_returns_401()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/logout", new { refreshToken = "whatever" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Officer_token_gets_403_on_admin_route()
    {
        var officer = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "policy-device");
        var admin = await LoginOkAsync(TestAuth.AdminUsername, TestAuth.AdminPassword, "policy-device");

        var forbidden = await GetAsync("/test/admin-only", officer.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal("FORBIDDEN", await CodeOf(forbidden));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/test/admin-only", admin.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Sixth_failed_login_within_a_minute_returns_429()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("rate-user", "bad")).StatusCode);

        var sixth = await LoginAsync("rate-user", "bad");
        Assert.Equal((HttpStatusCode)429, sixth.StatusCode);
        Assert.Equal("RATE_LIMITED", await CodeOf(sixth));

        // A different username is counted separately; the window then expires.
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("other-user", "bad")).StatusCode);
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddSeconds(61);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("rate-user", "bad")).StatusCode);
    }

    [Fact]
    public async Task Parallel_failed_logins_cannot_exceed_the_limit()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => LoginAsync("parallel-user", "bad")));

        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
        Assert.Equal(5, responses.Count(r => (int)r.StatusCode == 429));
    }

    [Fact]
    public async Task Seeder_runs_twice_and_leaves_exactly_two_users()
    {
        for (var i = 0; i < 2; i++)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<UserSeeder>().SeedAsync();
        }

        await using var db = _postgres.CreateDbContext();
        var users = await db.Users.ToListAsync();
        Assert.Equal(2, users.Count);
        Assert.Contains(users, u => u.Role == Role.Officer && u.Username == TestAuth.OfficerUsername);
        Assert.Contains(users, u => u.Role == Role.Admin && u.Username == TestAuth.AdminUsername);
    }

    private static UserSeeder Seeder(AppDbContext db, string officerUsername, string adminUsername) =>
        new(db, new FakeClock(), Microsoft.Extensions.Options.Options.Create(new AuthOptions
        {
            JwtKey = TestAuth.JwtKey,
            OfficerUsername = officerUsername,
            OfficerPassword = "officer-pw-123",
            AdminUsername = adminUsername,
            AdminPassword = "admin-pw-123",
        }));

    [Theory]
    [InlineData("counter", "counter")]
    [InlineData("counter", " Counter ")]
    public async Task Seeder_fails_fast_when_officer_and_admin_usernames_are_equal(string officer, string admin)
    {
        await using var db = _postgres.CreateDbContext();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Seeder(db, officer, admin).SeedAsync());

        Assert.Contains("must differ", ex.Message);
    }

    [Fact]
    public async Task Seeder_on_an_unmigrated_database_fails_with_a_clear_message()
    {
        var server = new Npgsql.NpgsqlConnectionStringBuilder(_postgres.ConnectionString) { Database = "postgres" }.ConnectionString;
        var name = $"unmigrated_{Guid.NewGuid():N}";
        await using (var connection = new Npgsql.NpgsqlConnection(server))
        {
            await connection.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>();
            AppDbContext.Configure(options, new Npgsql.NpgsqlConnectionStringBuilder(_postgres.ConnectionString) { Database = name }.ConnectionString);
            await using var db = new AppDbContext(options.Options);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Seeder(db, "counter", "rmc-admin").SeedAsync());

            Assert.Contains("not migrated", ex.Message);
            Assert.Contains("migration bundle", ex.Message);
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await using var connection = new Npgsql.NpgsqlConnection(server);
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Seeder_on_a_database_that_does_not_exist_fails_with_the_same_message()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        AppDbContext.Configure(options,
            new Npgsql.NpgsqlConnectionStringBuilder(_postgres.ConnectionString) { Database = $"missing_{Guid.NewGuid():N}" }.ConnectionString);
        await using var db = new AppDbContext(options.Options);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Seeder(db, "counter", "rmc-admin").SeedAsync());

        Assert.Contains("not migrated", ex.Message);
    }

    [Fact]
    public async Task RevokeAllForRole_revokes_only_that_roles_tokens()
    {
        var officer = await LoginOkAsync(TestAuth.OfficerUsername, TestAuth.OfficerPassword, "revoke-all");
        var admin = await LoginOkAsync(TestAuth.AdminUsername, TestAuth.AdminPassword, "revoke-all");

        await using (var scope = _factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TokenService>().RevokeAllForRoleAsync(Role.Officer);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = officer.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = admin.RefreshToken })).StatusCode);
    }
}
