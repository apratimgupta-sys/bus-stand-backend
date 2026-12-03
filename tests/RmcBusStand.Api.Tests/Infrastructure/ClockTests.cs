using Xunit;
using Microsoft.Extensions.DependencyInjection;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Infrastructure;

[Collection(PostgresCollection.Name)]
public class ClockTests
{
    private readonly ApiFactory _factory;

    public ClockTests(PostgresFixture postgres)
    {
        _factory = new ApiFactory(postgres.ConnectionString);
    }

    [Fact]
    public void Factory_resolves_the_fake_clock()
    {
        Assert.Same(_factory.Clock, _factory.Services.GetRequiredService<IClock>());
    }
}
