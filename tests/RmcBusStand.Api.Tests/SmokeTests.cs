using System.Net;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests;

[Collection(PostgresCollection.Name)]
public class SmokeTests : IDisposable
{
    private readonly ApiFactory _factory;

    public SmokeTests(PostgresFixture postgres)
    {
        _factory = new ApiFactory(postgres.ConnectionString);
    }

    [Fact]
    public async Task Unknown_route_without_a_token_returns_401()
    {
        // The fallback policy answers before routing can say 404, so anonymous callers cannot
        // probe which routes exist. With a token the answer is 404 NOT_FOUND (OpsTests).
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/nope");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public void Dispose() => _factory.Dispose();
}
