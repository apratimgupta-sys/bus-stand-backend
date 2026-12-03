using Microsoft.AspNetCore.Mvc;

namespace RmcBusStand.Api.Infrastructure;

/// <summary>RFC 7807 problem responses with a stable <c>code</c> extension.</summary>
public static class ApiProblem
{
    public const string ContentType = "application/problem+json";

    public static ObjectResult Result(int status, string code, string? detail = null, IDictionary<string, string[]>? errors = null)
    {
        var problem = Create(status, code, detail);
        if (errors is not null) problem.Extensions["errors"] = errors;
        var result = new ObjectResult(problem) { StatusCode = status };
        result.ContentTypes.Add(ContentType);
        return result;
    }

    public static Task WriteAsync(HttpContext context, int status, string code, string? detail = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = ContentType;
        return context.Response.WriteAsJsonAsync(Create(status, code, detail), (System.Text.Json.JsonSerializerOptions?)null, ContentType);
    }

    private static ProblemDetails Create(int status, string code, string? detail)
    {
        var problem = new ProblemDetails { Status = status, Title = code, Detail = detail };
        problem.Extensions["code"] = code;
        return problem;
    }
}
