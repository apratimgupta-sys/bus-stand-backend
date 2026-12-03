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
    public async Task Unknown_route_returns_404()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/nope");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    public void Dispose() => _factory.Dispose();
}
