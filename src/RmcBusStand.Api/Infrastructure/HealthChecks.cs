using RmcBusStand.Api.Data;

namespace RmcBusStand.Api.Infrastructure;

public static class HealthChecks
{
    public const string Path = "/health";

    public static IServiceCollection AddBusStandHealth(this IServiceCollection services)
    {
        services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database");
        return services;
    }

    public static IEndpointConventionBuilder MapBusStandHealth(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapHealthChecks(Path).AllowAnonymous();
}
