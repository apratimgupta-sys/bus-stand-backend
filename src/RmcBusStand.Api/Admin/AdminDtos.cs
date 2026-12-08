using System.Text.Json;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Sync;

namespace RmcBusStand.Api.Admin;

/// <summary>Fields left null are not changed. <c>Reason</c> is required.</summary>
public sealed record EditEntryRequest(Guid? BusId, int? Tickets, long? AmountPaise, string? Reason);

public sealed record VoidEntryRequest(string? Reason);

/// <summary>Totals cover non-voided entries only.</summary>
public sealed record DayTotals(int EntryCount, long Tickets, long AmountPaise);

public sealed record DayEntriesResponse(DateOnly Date, IReadOnlyList<EntryDto> Entries, DayTotals Totals);

public sealed record AuditRow(
    long Id,
    string Entity,
    Guid EntityId,
    string Action,
    JsonElement OldValues,
    JsonElement NewValues,
    string? Reason,
    string ActorRole,
    string? OfficerName,
    string? DeviceId,
    DateTimeOffset At);

public sealed record RejectedItemRow(
    long Id,
    Guid ItemId,
    string Kind,
    string Op,
    string Code,
    string DeviceId,
    JsonElement Payload,
    DateTimeOffset At);

public sealed record UpdateBusRequest(string? RegNo, int? BusType, bool? IsActive);

public sealed record AdminOfficerDto(Guid Id, string Name, bool IsActive);

public sealed record UpdateOfficerRequest(string? Name, bool? IsActive);

public sealed record OfficerPasswordRequest(string? NewPassword);

public static class AdminMapping
{
    public static BusDto ToDto(this Bus b) => new(b.Id, b.RegNo, (int)b.BusType, b.IsActive);

    public static AdminOfficerDto ToAdminDto(this Officer o) => new(o.Id, o.Name, o.IsActive);
}

// ---- vehicle passes, shifts and deposits (v2) ----

/// <summary>
/// Fields left null are not changed. <c>Reason</c> is required. <c>UpdatedAt</c>, when sent, must equal the
/// pass's current <c>updatedAt</c> or the call is 409 CONFLICT (someone else changed it).
/// </summary>
public sealed record EditPassRequest(Guid? VehicleTypeId, string? RegNo, long? FeePaise, string? Reason, DateTimeOffset? UpdatedAt);

public sealed record VoidPassRequest(string? Reason, DateTimeOffset? UpdatedAt);

/// <summary>Totals cover non-voided passes only.</summary>
public sealed record PassTypeTotal(Guid VehicleTypeId, string VehicleTypeName, int Count, long FeePaise);

public sealed record PassShiftTotal(string Shift, int Count, long FeePaise);

public sealed record PassTotals(int Count, long FeePaise, IReadOnlyList<PassTypeTotal> ByType, IReadOnlyList<PassShiftTotal> ByShift);

public sealed record DayPassesResponse(DateOnly Date, IReadOnlyList<PassDto> Passes, PassTotals Totals);

/// <summary>Fields left null are not changed.</summary>
public sealed record UpdateVehicleRequest(Guid? VehicleTypeId, string? RegNo);

/// <summary><c>Date</c> is YYYY-MM-DD; <c>Shift</c> is "morning" or "evening".</summary>
public sealed record RecordDepositRequest(string? Date, string? Shift, long? AmountPaise, string? Note);

public sealed record CorrectDepositRequest(long? AmountPaise, string? Note, string? Reason);

public sealed record DepositDto(
    Guid Id,
    DateOnly Date,
    string Shift,
    long AmountPaise,
    long ExpectedAtRecordingPaise,
    string? Note,
    DateTimeOffset RecordedAt,
    DateTimeOffset UpdatedAt);

public sealed record ShiftSummaryRow(
    string Shift,
    long TicketsPaise,
    long PassesPaise,
    long ExpectedPaise,
    DepositDto? Deposit,
    long? DifferencePaise,
    long? ChangedSinceDepositPaise);

public sealed record ShiftSummaryResponse(DateOnly Date, IReadOnlyList<ShiftSummaryRow> Shifts);

public static class DepositMapping
{
    public static DepositDto ToDto(this ShiftDeposit d) => new(
        d.Id, d.BusinessDate, RmcBusStand.Api.Domain.Shifts.Wire(d.Shift), RmcBusStand.Api.Fees.FeeService.ToPaise(d.Amount),
        RmcBusStand.Api.Fees.FeeService.ToPaise(d.ExpectedAtRecording), d.Note, d.RecordedAt, d.UpdatedAt);
}
