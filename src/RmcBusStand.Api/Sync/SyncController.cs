using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RmcBusStand.Api.Infrastructure;

namespace RmcBusStand.Api.Sync;

[ApiController]
[Route("api/sync")]
[Authorize(Policy = "Officer")]
public sealed class SyncController : ControllerBase
{
    private readonly PushProcessor _push;

    public SyncController(PushProcessor push)
    {
        _push = push;
    }

    [HttpPost("push")]
    public async Task<IActionResult> Push([FromBody] PushRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId))
            return ApiProblem.Result(400, "VALIDATION", "deviceId is required.");

        var officers = request.Officers ?? [];
        var buses = request.Buses ?? [];
        var entries = request.Entries ?? [];
        if (officers.Count + buses.Count + entries.Count > PushProcessor.MaxItems)
            return ApiProblem.Result(400, "VALIDATION", $"A push may carry at most {PushProcessor.MaxItems} items.");
        if (officers.Contains(null!) || buses.Contains(null!) || entries.Contains(null!))
            return ApiProblem.Result(400, "VALIDATION", "Items must not be null.");

        var response = await _push.ProcessAsync(request, request.DeviceId, ct);
        return response is null
            ? ApiProblem.Result(503, "RETRY", "The server was busy; send the same push again.")
            : Ok(response);
    }
}
