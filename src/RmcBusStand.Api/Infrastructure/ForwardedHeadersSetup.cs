using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace RmcBusStand.Api.Infrastructure;

/// <summary>
/// Honours X-Forwarded-For/Proto only from configured networks (ForwardedHeaders:KnownNetworks,
/// comma-separated CIDRs). With none configured the headers are ignored, so a client cannot spoof its IP.
/// </summary>
public static class ForwardedHeadersSetup
{
    public static IReadOnlyList<System.Net.IPNetwork> ParseNetworks(IConfiguration configuration) =>
        (configuration["ForwardedHeaders:KnownNetworks"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(System.Net.IPNetwork.Parse)
            .ToList();

    public static IServiceCollection AddBusStandForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var networks = ParseNetworks(configuration);
        if (networks.Count == 0) return services;

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var network in networks) options.KnownIPNetworks.Add(network);
        });
        return services;
    }

    public static IApplicationBuilder UseBusStandForwardedHeaders(this IApplicationBuilder app, IConfiguration configuration) =>
        ParseNetworks(configuration).Count == 0 ? app : app.UseForwardedHeaders();
}
