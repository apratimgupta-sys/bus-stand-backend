using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace RmcBusStand.Api.Tests.Infrastructure;

/// <summary>Test-only routes for exercising authorization policies.</summary>
[ApiController]
[Route("test")]
public sealed class ProbeController : ControllerBase
{
    [HttpGet("admin-only")]
    [Authorize(Policy = "Admin")]
    public IActionResult AdminOnly() => Ok();

    [HttpGet("officer-only")]
    [Authorize(Policy = "Officer")]
    public IActionResult OfficerOnly() => Ok();

    /// <summary>No authorization attribute at all: the fallback policy decides.</summary>
    [HttpGet("no-policy")]
    public IActionResult NoPolicy() => Ok();
}
