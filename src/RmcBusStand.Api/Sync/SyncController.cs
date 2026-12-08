using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Sync;

[ApiController]
[Route("api/sync")]
[Authorize(Policy = "Officer")]
public sealed class SyncController : ControllerBase
{
    private readonly PushProcessor _push;
    private readonly PullQuery _pull;

    public SyncController(PushProcessor push, PullQuery pull)
    {
        _push = push;
        _pull = pull;
    }

    /// <summary>
    /// <c>?v=2</c> asks for the v2 members (vehicle types, fee history, vehicles, passes, entry shift).
    /// Without it, or with any other value, the answer is exactly the v1 snapshot.
    /// </summary>
    [HttpGet("pull")]
    public async Task<IActionResult> Pull([FromQuery(Name = "v")] string? version, CancellationToken ct) =>
        Ok(await _pull.RunAsync(version == "2", ct));

    [HttpPost("push")]
    public async Task<IActionResult> Push([FromBody] PushRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId))
            return ApiProblem.Result(400, "VALIDATION", "deviceId is required.");
        if (request.DeviceId.Length > Limits.DeviceId)
            return ApiProblem.Result(400, "VALIDATION", $"deviceId may be at most {Limits.DeviceId} characters.");

        var officers = request.Officers ?? [];
        var buses = request.Buses ?? [];
        var entries = request.Entries ?? [];
        var vehicles = request.Vehicles ?? [];
        var passes = request.Passes ?? [];
        // The cap counts every array together, v2 ones included.
        if (officers.Count + buses.Count + entries.Count + vehicles.Count + passes.Count > PushProcessor.MaxItems)
            return ApiProblem.Result(400, "VALIDATION", $"A push may carry at most {PushProcessor.MaxItems} items.");
        if (officers.Contains(null!) || buses.Contains(null!) || entries.Contains(null!)
            || vehicles.Contains(null!) || passes.Contains(null!))
            return ApiProblem.Result(400, "VALIDATION", "Items must not be null.");

        var response = await _push.ProcessAsync(request, request.DeviceId, ct);
        return response is null
            ? ApiProblem.Result(503, "RETRY", "The server was busy; send the same push again.")
            : Ok(response);
    }
}
