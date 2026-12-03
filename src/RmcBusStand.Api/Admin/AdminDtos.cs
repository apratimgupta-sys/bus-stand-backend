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
    public static EntryDto ToDto(this Entry e) => new(
        e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, (int)e.BusTypeSnapshot, e.OfficerNameSnapshot,
        e.Tickets, (long)(e.Amount * 100m), e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason);

    public static BusDto ToDto(this Bus b) => new(b.Id, b.RegNo, (int)b.BusType, b.IsActive);

    public static AdminOfficerDto ToAdminDto(this Officer o) => new(o.Id, o.Name, o.IsActive);
}
