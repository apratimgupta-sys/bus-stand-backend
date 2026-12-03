using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace RmcBusStand.Api.Tests.Infrastructure;

/// <summary>Test-only routes for the error handler and forwarded-headers tests.</summary>
[ApiController]
[Route("test/ops")]
public sealed class OpsProbeController : ControllerBase
{
    [HttpGet("throw")]
    public IActionResult Throw() => throw new InvalidOperationException("secret-internal-detail");

    [HttpGet("ip")]
    public IActionResult Ip() => Ok(new { ip = HttpContext.Connection.RemoteIpAddress?.ToString() });

    [HttpPost("number")]
    public IActionResult Number([FromBody] NumberRequest request) => Ok(request);

    public sealed record NumberRequest(int Value);
}

/// <summary>Sets a fixed peer address before the pipeline, as a reverse proxy connection would have.</summary>
internal sealed class FixedRemoteIpStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.1.2.3");
            await nextMiddleware();
        });
        next(app);
    };
}

[Collection(PostgresCollection.Name)]
public class OpsTests : IDisposable
{
    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public OpsTests(PostgresFixture postgres)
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

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Health_returns_200_when_db_is_up()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_returns_503_when_db_is_down()
    {
        // The API seeds users at startup, so a real DB outage cannot be booted in-process;
        // an always-unhealthy check proves the endpoint maps failures to 503.
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(s =>
            s.AddHealthChecks().AddCheck("down", () => HealthCheckResult.Unhealthy("down"))));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Unhandled_exception_returns_500_problem_details_without_stack_trace()
    {
        var response = await _client.GetAsync("/test/ops/throw");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("INTERNAL", JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("secret-internal-detail", body);
        Assert.DoesNotContain("InvalidOperationException", body);
        Assert.DoesNotContain(" at ", body);
    }

    [Fact]
    public async Task Model_validation_error_returns_400_with_code_VALIDATION()
    {
        var response = await _client.PostAsJsonAsync("/test/ops/number", new { value = "not-a-number" });
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", json.GetProperty("code").GetString());
        Assert.True(json.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task Out_of_range_number_returns_400_with_code_VALIDATION()
    {
        var content = new StringContent("{\"value\": 99999999999999}", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/test/ops/number", content);
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", json.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Malformed_json_on_login_returns_400_with_code_VALIDATION()
    {
        var content = new StringContent("{\"username\":", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/auth/login", content);
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", json.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Missing_body_returns_400_with_code_VALIDATION()
    {
        var content = new StringContent("", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/auth/login", content);
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", json.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Wrong_content_type_returns_415_with_code_VALIDATION()
    {
        var content = new StringContent("username=a", Encoding.UTF8, "text/plain");

        var response = await _client.PostAsync("/api/auth/login", content);
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("VALIDATION", json.GetProperty("code").GetString());
    }

    private async Task<string?> GetIpAsync(HttpClient client, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/ops/ip");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        var response = await client.SendAsync(request);
        return (await ReadJsonAsync(response)).GetProperty("ip").GetString();
    }

    [Fact]
    public async Task Forwarded_for_is_used_when_peer_is_in_a_known_network()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:KnownNetworks", "10.0.0.0/8");
            builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, FixedRemoteIpStartupFilter>());
        });
        using var client = factory.CreateClient();

        Assert.Equal("203.0.113.9", await GetIpAsync(client, "203.0.113.9"));
    }

    [Fact]
    public async Task Forwarded_for_is_ignored_when_no_known_network_is_configured()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, FixedRemoteIpStartupFilter>()));
        using var client = factory.CreateClient();

        Assert.Equal("10.1.2.3", await GetIpAsync(client, "203.0.113.9"));
    }
}
