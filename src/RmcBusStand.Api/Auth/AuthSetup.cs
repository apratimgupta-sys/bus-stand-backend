using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Auth;

public static class AuthSetup
{
    public static IServiceCollection AddBusStandAuth(this IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
        if (Encoding.UTF8.GetByteCount(options.JwtKey) < AuthOptions.MinKeyBytes)
            throw new InvalidOperationException(
                $"Auth:JwtKey (env Auth__JwtKey) must be at least {AuthOptions.MinKeyBytes} bytes.");

        services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
        services.AddScoped<TokenService>();
        services.AddScoped<UserSeeder>();
        services.AddSingleton<LoginRateLimiter>();
        services.AddHostedService<UserSeederHostedService>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = TokenService.SigningKey(options.JwtKey),
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                NameClaimType = "name",
                RoleClaimType = "role",
                ClockSkew = TimeSpan.Zero,
            };
            o.Events = new JwtBearerEvents
            {
                OnChallenge = ctx =>
                {
                    ctx.HandleResponse();
                    return ApiProblem.WriteAsync(ctx.HttpContext, 401, "UNAUTHORIZED");
                },
                OnForbidden = ctx => ApiProblem.WriteAsync(ctx.HttpContext, 403, "FORBIDDEN"),
            };
        });

        // Token lifetime is judged by IClock so tests (and only tests) can move time.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IClock>((o, clock) =>
                o.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, _) =>
                    (notBefore is null || notBefore.Value <= clock.UtcNow.UtcDateTime)
                    && expires is not null && expires.Value > clock.UtcNow.UtcDateTime);

        // Anything not marked otherwise needs a signed-in user; login, refresh and /health opt out.
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy("Officer", p => p.RequireRole("Officer"))
            .AddPolicy("Admin", p => p.RequireRole("Admin"));

        return services;
    }
}
