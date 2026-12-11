using System.Net;
using Xunit;

namespace RmcBusStand.Api.Tests.Infrastructure;

[Collection(PostgresCollection.Name)]
public class CorsTests : IDisposable
{
    private const string Allowed = "http://localhost:5173";

    private readonly ApiFactory _baseFactory;
    private readonly HttpClient _client;

    public CorsTests(PostgresFixture postgres)
    {
        _baseFactory = new ApiFactory(postgres.ConnectionString);
        _client = WithOrigins("http://localhost:5173, https://web.example,,");
    }

    private readonly List<IDisposable> _disposables = new();

    private HttpClient WithOrigins(string? origins)
    {
        var factory = origins is null
            ? _baseFactory
            : _baseFactory.WithWebHostBuilder(b => b.UseSetting("Cors:AllowedOrigins", origins));
        if (origins is not null) _disposables.Add(factory);
        var client = factory.CreateClient();
        _disposables.Add(client);
        return client;
    }

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        _baseFactory.Dispose();
    }

    private static HttpRequestMessage Preflight(string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/sync/push");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        return request;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    [Fact]
    public async Task Preflight_from_allowed_origin_is_allowed()
    {
        var response = await _client.SendAsync(Preflight(Allowed));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
        var allowHeaders = Header(response, "Access-Control-Allow-Headers")!.ToLowerInvariant();
        Assert.Contains("authorization", allowHeaders);
        Assert.Contains("content-type", allowHeaders);
        Assert.Equal("600", Header(response, "Access-Control-Max-Age"));
        Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task Response_exposes_Content_Disposition_to_the_allowed_origin()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", Allowed);
        var response = await _client.SendAsync(request);

        Assert.Contains("Content-Disposition", Header(response, "Access-Control-Expose-Headers")!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_origin_gets_no_cors_headers()
    {
        var response = await _client.SendAsync(Preflight("https://evil.example"));

        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Get_from_allowed_origin_carries_header()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", Allowed);
        var response = await _client.SendAsync(request);

        Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task No_origins_configured_means_no_cors()
    {
        var client = WithOrigins(null);

        var response = await client.SendAsync(Preflight(Allowed));

        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Unauthorized_response_still_has_cors_header()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/entries");
        request.Headers.Add("Origin", Allowed);
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(Allowed, Header(response, "Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://web.example/app")]
    public void Invalid_origin_entry_fails_startup(string origin)
    {
        using var factory = _baseFactory.WithWebHostBuilder(b => b.UseSetting("Cors:AllowedOrigins", origin));
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Cors:AllowedOrigins", ex.ToString());
    }
}
