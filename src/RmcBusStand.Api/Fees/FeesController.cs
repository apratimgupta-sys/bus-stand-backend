using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RmcBusStand.Api.Admin;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Fees;

/// <summary>Fee list, fee changes and vehicle types. Both roles; online only.</summary>
[ApiController]
[Authorize(Roles = "Officer,Admin")]
public sealed class FeesController : ControllerBase
{
    private readonly FeeService _fees;

    public FeesController(FeeService fees)
    {
        _fees = fees;
    }

    [HttpGet("api/fees")]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await _fees.ListAsync(ct));

    [HttpPost("api/fees/changes")]
    public async Task<IActionResult> Change([FromBody] ChangeFeeRequest request, CancellationToken ct)
    {
        var result = await _fees.ChangeFeeAsync(request, Caller(), ct);
        return result.Code is null ? Created($"/api/fees/{result.Value!.Id}", result.Value) : Problem(result.Code);
    }

    [HttpPost("api/vehicle-types")]
    public async Task<IActionResult> CreateType([FromBody] CreateVehicleTypeRequest request, CancellationToken ct)
    {
        var result = await _fees.CreateTypeAsync(request, Caller(), ct);
        return result.Code is null ? Created($"/api/vehicle-types/{result.Value!.Id}", result.Value) : Problem(result.Code);
    }

    [HttpPut("api/vehicle-types/{id:guid}/active")]
    public async Task<IActionResult> SetActive(Guid id, [FromBody] SetActiveRequest request, CancellationToken ct)
    {
        var result = await _fees.SetActiveAsync(id, request.IsActive, request.OfficerId, Caller(), ct);
        return result.Code is null ? Ok(result.Value) : Problem(result.Code);
    }

    private FeeCaller Caller()
    {
        var role = User.IsInRole(nameof(Role.Admin)) ? Role.Admin : Role.Officer;
        return new FeeCaller(role, Guid.TryParse(User.FindFirst("sub")?.Value, out var id) ? id : null);
    }

    private static IActionResult Problem(string code) => code switch
    {
        "NOT_FOUND" => ApiProblem.Result(404, code),
        "CONFLICT" => ApiProblem.Result(409, code),
        _ => ApiProblem.Result(400, "VALIDATION"),
    };
}
