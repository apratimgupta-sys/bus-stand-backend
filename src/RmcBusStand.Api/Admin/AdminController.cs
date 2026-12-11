using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Infrastructure;
using RmcBusStand.Api.Fees;
using RmcBusStand.Api.Sync;

namespace RmcBusStand.Api.Admin;

[ApiController]
[Route("api/admin")]
[Authorize(Policy = "Admin")]
public sealed class AdminController : ControllerBase
{
    public const int MaxAuditRows = 500;
    public const int MaxRejectedRows = 500;
    public const int MaxVehicleRows = 200;

    private static readonly Actor AdminActor = new(Role.Admin, null, null);

    private readonly AppDbContext _db;
    private readonly EntryWriter _entries;
    private readonly MasterWriter _masters;
    private readonly MasterAdmin _admin;
    private readonly PassAdmin _passAdmin;
    private readonly ShiftSummaryQuery _shifts;
    private readonly DepositService _deposits;
    private readonly DashboardQuery _dashboard;
    private readonly PassExport _export;
    private readonly IClock _clock;

    public AdminController(
        AppDbContext db, EntryWriter entries, MasterWriter masters, MasterAdmin admin,
        PassAdmin passAdmin, ShiftSummaryQuery shifts, DepositService deposits, DashboardQuery dashboard, PassExport export, IClock clock)
    {
        _db = db;
        _entries = entries;
        _masters = masters;
        _admin = admin;
        _passAdmin = passAdmin;
        _shifts = shifts;
        _deposits = deposits;
        _dashboard = dashboard;
        _export = export;
        _clock = clock;
    }

    // ---- dashboard ----

    /// <summary>
    /// <c>from</c>, <c>to</c> (YYYY-MM-DD business dates, ≤ 366 days, not after today IST, not before 2020-01-01),
    /// repeated <c>vehicleTypeId</c> and <c>officerId</c>, optional <c>shift</c>. See sync-contract §7.4.
    /// </summary>
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard(CancellationToken ct)
    {
        var bound = await DashboardFilterBinder.BindAsync(Request.Query, BusinessDate.FromUtc(_clock.UtcNow), _db, ct);
        if (bound.Error is { } error)
            return ApiProblem.Result(400, "VALIDATION", error);
        return Ok(await _dashboard.GetAsync(bound.Filter!, bound.Range!, ct));
    }

    /// <summary>
    /// CSV of the filtered passes (voided included), streamed. Same query string and validation as the dashboard.
    /// See sync-contract §7.4.
    /// </summary>
    [HttpGet("passes/export")]
    public async Task<IActionResult> ExportPasses(CancellationToken ct)
    {
        var bound = await DashboardFilterBinder.BindAsync(Request.Query, BusinessDate.FromUtc(_clock.UtcNow), _db, ct);
        if (bound.Error is { } error)
            return ApiProblem.Result(400, "VALIDATION", error);
        Response.ContentType = PassExport.ContentType;
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{PassExport.FileName(bound.Filter!)}\"";
        await _export.WriteAsync(Response.Body, bound.Filter!, ct);
        return new EmptyResult();
    }

    [HttpGet("entries")]
    public async Task<IActionResult> DayEntries([FromQuery] string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return ApiProblem.Result(400, "VALIDATION", "date must be YYYY-MM-DD.");

        var entries = await _db.Entries.AsNoTracking()
            .Where(e => e.BusinessDate == day)
            .OrderByDescending(e => e.DeviceCreatedAt).ThenByDescending(e => e.Id)
            .ToListAsync(ct);
        var live = entries.Where(e => !e.IsVoided).ToList();
        var totals = new DayTotals(live.Count, live.Sum(e => (long)e.Tickets), live.Sum(e => (long)(e.Amount * 100m)));
        return Ok(new DayEntriesResponse(day, entries.Select(e => e.ToDto()).ToList(), totals));
    }

    [HttpPut("entries/{id:guid}")]
    public async Task<IActionResult> EditEntry(Guid id, [FromBody] EditEntryRequest request, CancellationToken ct)
    {
        var busId = request.BusId;
        if (busId is { } given)
            busId = await _masters.ResolveBusIdAsync(given, ct) ?? given; // unknown ids are rejected by the writer
        var result = await _entries.UpdateAsync(id, new EntryChange(busId, request.Tickets, request.AmountPaise), AdminActor, request.Reason, ct);
        return await EntryResultAsync(id, result, ct);
    }

    [HttpPost("entries/{id:guid}/void")]
    public async Task<IActionResult> VoidEntry(Guid id, [FromBody] VoidEntryRequest request, CancellationToken ct)
    {
        var result = await _entries.VoidAsync(id, request.Reason ?? string.Empty, AdminActor, ct);
        return await EntryResultAsync(id, result, ct);
    }

    // ---- vehicle passes ----

    /// <summary>
    /// Every pass of a business date (voided included), newest first. <c>feeDiffers=true|false</c> filters the
    /// list only; the totals always cover the whole day's non-voided passes.
    /// </summary>
    [HttpGet("passes")]
    public async Task<IActionResult> DayPasses([FromQuery] string? date, [FromQuery] string? feeDiffers, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return ApiProblem.Result(400, "VALIDATION", "date must be YYYY-MM-DD.");
        bool? filter = null;
        if (!string.IsNullOrEmpty(feeDiffers))
        {
            if (!bool.TryParse(feeDiffers, out var parsed))
                return ApiProblem.Result(400, "VALIDATION", "feeDiffers must be true or false.");
            filter = parsed;
        }

        var passes = await _db.VehiclePasses.AsNoTracking()
            .Where(p => p.BusinessDate == day)
            .OrderByDescending(p => p.DeviceCreatedAt).ThenByDescending(p => p.Id)
            .ToListAsync(ct);
        var live = passes.Where(p => !p.IsVoided).ToList();
        var byType = live.GroupBy(p => p.VehicleTypeId)
            .Select(g => new PassTypeTotal(g.Key, g.First().VehicleTypeNameSnapshot, g.Count(), g.Sum(p => FeeService.ToPaise(p.Fee))))
            .OrderBy(t => t.VehicleTypeName).ToList();
        var byShift = ShiftSummaryQuery.AllShifts
            .Select(s => new PassShiftTotal(Shifts.Wire(s), live.Count(p => p.Shift == s), live.Where(p => p.Shift == s).Sum(p => FeeService.ToPaise(p.Fee))))
            .ToList();
        var totals = new PassTotals(live.Count, live.Sum(p => FeeService.ToPaise(p.Fee)), byType, byShift);
        var listed = passes.Where(p => filter is not { } f || p.FeeDiffers == f).Select(p => p.ToDto()).ToList();
        return Ok(new DayPassesResponse(day, listed, totals));
    }

    [HttpPut("passes/{id:guid}")]
    public async Task<IActionResult> EditPass(Guid id, [FromBody] EditPassRequest request, CancellationToken ct) =>
        Respond(await _passAdmin.EditAsync(id, request, ct));

    [HttpPost("passes/{id:guid}/void")]
    public async Task<IActionResult> VoidPass(Guid id, [FromBody] VoidPassRequest request, CancellationToken ct) =>
        Respond(await _passAdmin.VoidAsync(id, request, ct));

    [HttpGet("passes/{id:guid}/audit")]
    public async Task<IActionResult> PassAudit(Guid id, CancellationToken ct)
    {
        if (!await _db.VehiclePasses.AnyAsync(p => p.Id == id, ct))
            return ApiProblem.Result(404, "NOT_FOUND");
        var rows = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.Entity == "VehiclePass" && a.EntityId == id)
            .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(MaxAuditRows).ToListAsync(ct);
        return Ok(rows.Select(a => new AuditRow(
            a.Id, a.Entity, a.EntityId, a.Action, ParseJson(a.OldValues), ParseJson(a.NewValues), a.Reason,
            a.ActorRole, a.OfficerName, a.DeviceId, a.At)));
    }

    /// <summary>Every vehicle, active or not, by registration; <c>q</c> matches inside the registration key (spaces, case, punctuation ignored).</summary>
    [HttpGet("vehicles")]
    public async Task<IActionResult> Vehicles([FromQuery] string? q, CancellationToken ct)
    {
        var query = _db.Vehicles.AsNoTracking();
        var key = string.IsNullOrWhiteSpace(q) ? "" : Keys.RegKey(q.Trim());
        if (key.Length > 0)
            query = query.Where(v => v.RegKey.Contains(key));
        return Ok(await query.OrderBy(v => v.RegNo).ThenBy(v => v.Id).Take(MaxVehicleRows)
            .Select(v => new VehicleDto(v.Id, v.RegNo, v.VehicleTypeId, v.IsActive)).ToListAsync(ct));
    }

    [HttpPut("vehicles/{id:guid}")]
    public async Task<IActionResult> UpdateVehicle(Guid id, [FromBody] UpdateVehicleRequest request, CancellationToken ct) =>
        Respond(await _admin.UpdateVehicleAsync(id, request, ct));

    // ---- shifts and deposits ----

    [HttpGet("shifts")]
    public async Task<IActionResult> ShiftSummary([FromQuery] string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return ApiProblem.Result(400, "VALIDATION", "date must be YYYY-MM-DD.");
        return Ok(await _shifts.GetAsync(day, ct));
    }

    [HttpPost("deposits")]
    public async Task<IActionResult> RecordDeposit([FromBody] RecordDepositRequest request, CancellationToken ct)
    {
        var userId = Guid.TryParse(User.FindFirst("sub")?.Value, out var id) ? id : (Guid?)null;
        var outcome = await _deposits.RecordAsync(request, userId, ct);
        return outcome.Code is null ? Created($"/api/admin/deposits/{outcome.Value!.Id}", outcome.Value) : Problem(outcome.Code);
    }

    [HttpPut("deposits/{id:guid}")]
    public async Task<IActionResult> CorrectDeposit(Guid id, [FromBody] CorrectDepositRequest request, CancellationToken ct) =>
        Respond(await _deposits.CorrectAsync(id, request, ct));

    /// <summary>
    /// <c>from</c> and <c>to</c> are ISO-8601 timestamps (UTC unless an offset is given), both
    /// inclusive, or plain dates (YYYY-MM-DD) meaning whole IST days: <c>from=2026-12-03</c>
    /// starts at 00:00 IST and <c>to=2026-12-03</c> ends at midnight IST. Newest first, at most 500 rows.
    /// </summary>
    [HttpGet("audit")]
    public async Task<IActionResult> Audit(
        [FromQuery] string? entity, [FromQuery] string? entityId, [FromQuery] string? from, [FromQuery] string? to, CancellationToken ct)
    {
        Guid? entityGuid = null;
        if (!string.IsNullOrEmpty(entityId))
        {
            if (!Guid.TryParse(entityId, out var parsed))
                return ApiProblem.Result(400, "VALIDATION", "entityId must be a UUID.");
            entityGuid = parsed;
        }
        if (!TryParseRange(from, to, out var fromAt, out var toBefore))
            return ApiProblem.Result(400, "VALIDATION", "from and to must be ISO-8601 timestamps or YYYY-MM-DD dates.");

        var query = _db.AuditLogs.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(entity))
            query = query.Where(a => a.Entity == entity);
        if (entityGuid is { } eid)
            query = query.Where(a => a.EntityId == eid);
        if (fromAt is { } f)
            query = query.Where(a => a.At >= f);
        if (toBefore is { } t)
            query = query.Where(a => a.At < t);

        var rows = await query.OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(MaxAuditRows).ToListAsync(ct);
        return Ok(rows.Select(a => new AuditRow(
            a.Id, a.Entity, a.EntityId, a.Action, ParseJson(a.OldValues), ParseJson(a.NewValues), a.Reason,
            a.ActorRole, a.OfficerName, a.DeviceId, a.At)));
    }

    /// <summary>
    /// Push items the server rejected, with each item as the phone sent it. <c>from</c> and
    /// <c>to</c> as for the audit query. Newest first, at most 500 rows.
    /// </summary>
    [HttpGet("rejected-items")]
    public async Task<IActionResult> RejectedItems([FromQuery] string? from, [FromQuery] string? to, CancellationToken ct)
    {
        if (!TryParseRange(from, to, out var fromAt, out var toBefore))
            return ApiProblem.Result(400, "VALIDATION", "from and to must be ISO-8601 timestamps or YYYY-MM-DD dates.");

        var query = _db.RejectedItems.AsNoTracking().AsQueryable();
        if (fromAt is { } f)
            query = query.Where(r => r.At >= f);
        if (toBefore is { } t)
            query = query.Where(r => r.At < t);

        var rows = await query.OrderByDescending(r => r.At).ThenByDescending(r => r.Id).Take(MaxRejectedRows).ToListAsync(ct);
        return Ok(rows.Select(r => new RejectedItemRow(r.Id, r.ItemId, r.Kind, r.Op, r.Code, r.DeviceId, ParseJson(r.Payload), r.At)));
    }

    [HttpGet("buses")]
    public async Task<IActionResult> Buses(CancellationToken ct) =>
        Ok(await _db.Buses.AsNoTracking().OrderBy(b => b.RegNo).Select(b => new BusDto(b.Id, b.RegNo, (int)b.BusType, b.IsActive)).ToListAsync(ct));

    [HttpPut("buses/{id:guid}")]
    public async Task<IActionResult> UpdateBus(Guid id, [FromBody] UpdateBusRequest request, CancellationToken ct) =>
        Respond(await _admin.UpdateBusAsync(id, request, ct));

    [HttpGet("officers")]
    public async Task<IActionResult> Officers(CancellationToken ct) =>
        Ok(await _db.Officers.AsNoTracking().OrderBy(o => o.Name).Select(o => new AdminOfficerDto(o.Id, o.Name, o.IsActive)).ToListAsync(ct));

    [HttpPut("officers/{id:guid}")]
    public async Task<IActionResult> UpdateOfficer(Guid id, [FromBody] UpdateOfficerRequest request, CancellationToken ct) =>
        Respond(await _admin.UpdateOfficerAsync(id, request, ct));

    [HttpPut("officer-password")]
    public async Task<IActionResult> OfficerPassword([FromBody] OfficerPasswordRequest request, CancellationToken ct)
    {
        var code = await _admin.ChangeOfficerPasswordAsync(request.NewPassword, ct);
        return code is null ? NoContent() : Problem(code);
    }

    private async Task<IActionResult> EntryResultAsync(Guid id, WriteResult result, CancellationToken ct)
    {
        if (result.Status == WriteStatus.Rejected)
            return Problem(result.Code ?? "VALIDATION");
        var entry = await _db.Entries.AsNoTracking().SingleAsync(e => e.Id == id, ct);
        return Ok(entry.ToDto());
    }

    private IActionResult Respond<T>(Outcome<T> outcome) => outcome.Code is { } code ? Problem(code) : Ok(outcome.Value);

    private static ObjectResult Problem(string code) => code switch
    {
        "NOT_FOUND" => ApiProblem.Result(404, code),
        "CONFLICT" => ApiProblem.Result(409, code),
        _ => ApiProblem.Result(400, code),
    };

    private static readonly TimeSpan Ist = new(5, 30, 0);

    /// <summary>
    /// Parses an inclusive <c>from</c> and an exclusive upper bound from <c>to</c>. A plain date is
    /// a whole IST day; a timestamp is inclusive (its upper bound is one microsecond later, the
    /// database's resolution).
    /// </summary>
    private static bool TryParseRange(string? from, string? to, out DateTimeOffset? fromAt, out DateTimeOffset? toBefore)
    {
        toBefore = null;
        if (!TryParseInstant(from, out fromAt, out _) || !TryParseInstant(to, out var toAt, out var toIsDate))
            return false;
        if (toAt is { } t)
            toBefore = toIsDate ? t.AddDays(1) : t.AddTicks(TimeSpan.TicksPerMicrosecond);
        return true;
    }

    /// <summary>A plain YYYY-MM-DD date is 00:00 IST on that day; a timestamp is UTC unless an offset is given.</summary>
    private static bool TryParseInstant(string? value, out DateTimeOffset? at, out bool isDate)
    {
        at = null;
        isDate = false;
        if (string.IsNullOrEmpty(value))
            return true;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            at = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Ist).ToUniversalTime();
            isDate = true;
            return true;
        }
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        at = parsed;
        return true;
    }

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
