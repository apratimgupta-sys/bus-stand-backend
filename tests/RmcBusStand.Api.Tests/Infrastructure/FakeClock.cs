using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Infrastructure;

public sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
}
