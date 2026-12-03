using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace RmcBusStand.Api.Infrastructure;

/// <summary>Turns any unhandled exception into a 500 problem response with no internals in the body.</summary>
public sealed class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) => _logger = logger;

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        _logger.LogError(exception, "Unhandled exception for {Method} {Path}", context.Request.Method, context.Request.Path.Value);
        await ApiProblem.WriteAsync(context, StatusCodes.Status500InternalServerError, "INTERNAL", "An unexpected error occurred.");
        return true;
    }
}

public static class ErrorHandling
{
    public static IServiceCollection AddBusStandErrors(this IServiceCollection services)
    {
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            // Framework-generated problems (415, and the status-code pages for empty 404/405
            // responses) carry no code; give them the stable one.
            var problem = context.ProblemDetails;
            if (problem.Extensions.ContainsKey("code")) return;
            var code = problem.Status switch
            {
                StatusCodes.Status400BadRequest or StatusCodes.Status415UnsupportedMediaType => "VALIDATION",
                StatusCodes.Status401Unauthorized => "UNAUTHORIZED",
                StatusCodes.Status403Forbidden => "FORBIDDEN",
                StatusCodes.Status404NotFound => "NOT_FOUND",
                StatusCodes.Status405MethodNotAllowed => "METHOD_NOT_ALLOWED",
                _ => null,
            };
            if (code is not null) problem.Extensions["code"] = code;
        });
        services.Configure<ApiBehaviorOptions>(options =>
            options.InvalidModelStateResponseFactory = context =>
            {
                var errors = context.ModelState
                    .Where(e => e.Value is { Errors.Count: > 0 })
                    .ToDictionary(
                        e => e.Key,
                        e => e.Value!.Errors
                            .Select(x => string.IsNullOrEmpty(x.ErrorMessage) ? "The value is invalid." : x.ErrorMessage)
                            .ToArray());
                return ApiProblem.Result(StatusCodes.Status400BadRequest, "VALIDATION", "The request is invalid.", errors);
            });
        return services;
    }
}
