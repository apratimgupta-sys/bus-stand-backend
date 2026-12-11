namespace RmcBusStand.Api.Infrastructure;

/// <summary>
/// CORS for the browser web app. Origins come from Cors:AllowedOrigins (comma-separated exact
/// origins such as https://web.example). With none configured CORS is not registered at all,
/// so cross-origin browsers are refused as before.
/// </summary>
public static class CorsSetup
{
    private const string PolicyName = "web";

    public static IReadOnlyList<string> ParseOrigins(IConfiguration configuration)
    {
        var origins = (configuration["Cors:AllowedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        foreach (var origin in origins)
        {
            // Must be scheme://host[:port] only; a wildcard or a path would never match a browser Origin.
            var valid = origin != "*"
                && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && uri.AbsolutePath == "/"
                && string.IsNullOrEmpty(uri.Query)
                && string.IsNullOrEmpty(uri.Fragment)
                && !origin.EndsWith('/');
            if (!valid)
                throw new InvalidOperationException(
                    $"Cors:AllowedOrigins entry '{origin}' is invalid; use exact origins like https://web.example (no '*', no path).");
        }
        return origins;
    }

    public static IServiceCollection AddBusStandCors(this IServiceCollection services, IConfiguration configuration)
    {
        var origins = ParseOrigins(configuration);
        if (origins.Count == 0) return services;

        services.AddCors(options => options.AddPolicy(PolicyName, policy => policy
            .WithOrigins(origins.ToArray())
            .WithMethods("GET", "POST", "PUT")
            .WithHeaders("Authorization", "Content-Type")
            .WithExposedHeaders("Content-Disposition") // the CSV export names its file here; a browser hides it otherwise
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
        return services;
    }

    public static IApplicationBuilder UseBusStandCors(this IApplicationBuilder app, IConfiguration configuration) =>
        ParseOrigins(configuration).Count == 0 ? app : app.UseCors(PolicyName);
}
