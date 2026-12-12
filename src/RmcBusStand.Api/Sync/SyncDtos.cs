using System.Text.Json.Serialization;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Sync;

/// <summary>
/// Body of <c>POST /api/sync/push</c>. Null or absent lists are treated as empty. <c>Vehicles</c>
/// and <c>Passes</c> are the v2 additions; a v1 phone never sends them.
/// </summary>
public sealed record PushRequest(
    string? DeviceId,
    List<PushOfficer>? Officers,
    List<PushBus>? Buses,
    List<PushEntry>? Entries,
    List<PushVehicle>? Vehicles = null,
    List<PushPass>? Passes = null);

public sealed record PushOfficer(Guid Id, string? Name, DateTimeOffset? CreatedAt);

public sealed record PushBus(Guid Id, string? RegNo, int? BusType, DateTimeOffset? CreatedAt);

/// <summary>
/// <c>Op</c> is <c>create</c>, <c>update</c> or <c>void</c>; the other fields apply per op.
/// On create, <c>OfficerId</c> is the entry's officer. On update and void it is the officer on
/// duty who made the change (optional, for the audit only), and <c>OpId</c> (the phone's outbox
/// row id) is required: an op id already applied is a duplicate.
/// </summary>
public sealed record PushEntry(
    string? Op,
    Guid Id,
    Guid? BusId,
    Guid? OfficerId,
    int? Tickets,
    long? AmountPaise,
    DateTimeOffset? DeviceCreatedAt,
    string? VoidReason,
    Guid? OpId = null);

/// <summary>
/// A vehicle op (v2). <c>Op</c> is <c>create</c> (also when missing) or <c>setType</c>. Create: matched
/// to existing vehicles by registration key, like buses. SetType: the counter relists the vehicle
/// (<c>Id</c>, which may be a merged alias) under <c>VehicleTypeId</c>; <c>OfficerId</c> is the officer
/// on duty (audit only). SetType is idempotent and has no op id.
/// </summary>
public sealed record PushVehicle(
    Guid Id, string? RegNo, Guid? VehicleTypeId, DateTimeOffset? CreatedAt, string? Op = null, Guid? OfficerId = null);

/// <summary>
/// A vehicle pass op (v2): <c>create</c>, <c>update</c> or <c>void</c>, with the same rules as
/// <see cref="PushEntry"/>. On create, <c>OfficerId</c> is the pass's officer and
/// <c>VehicleTypeId</c> / <c>FeePaise</c> are the type and fee the device charged. On update and
/// void, <c>OfficerId</c> is the officer on duty (audit only) and <c>OpId</c> is required.
/// </summary>
public sealed record PushPass(
    string? Op,
    Guid Id,
    Guid? VehicleId,
    Guid? OfficerId,
    Guid? VehicleTypeId,
    long? FeePaise,
    DateTimeOffset? DeviceCreatedAt,
    string? VoidReason,
    Guid? OpId = null);

/// <summary>One result per pushed item, in request order (officers, buses, entries, then vehicles, then passes).</summary>
public sealed record PushResponse(IReadOnlyList<ItemResult> Results);

/// <summary>
/// <c>Entry</c> / <c>Pass</c> is the current server record, sent with a rejected entry or pass
/// update or void when the record exists. Members that do not apply are left out of the JSON.
/// </summary>
public sealed record ItemResult(
    Guid Id,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CanonicalId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntryDto? Entry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PassDto? Pass = null)
{
    public const string AcceptedStatus = "accepted";
    public const string DuplicateStatus = "duplicate";
    public const string MergedStatus = "merged";
    public const string RejectedStatus = "rejected";

    public static ItemResult Accepted(Guid id) => new(id, AcceptedStatus, null, null);

    public static ItemResult Duplicate(Guid id, Guid? canonicalId = null) => new(id, DuplicateStatus, canonicalId, null);

    public static ItemResult Merged(Guid id, Guid canonicalId) => new(id, MergedStatus, canonicalId, null);

    public static ItemResult Rejected(Guid id, string code) => new(id, RejectedStatus, null, code);
}

/// <summary>
/// Body of <c>GET /api/sync/pull</c>: the counter's cache refresh. The v1 members come first and
/// are unchanged. <c>VehicleTypes</c>, <c>FeeHistory</c>, <c>Vehicles</c> and <c>Passes</c> (and each
/// entry's <c>shift</c>) are the v2 additions, sent only to a client that asks with <c>?v=2</c>;
/// otherwise they are null and left out, so a v1 phone gets exactly the v1 JSON.
/// </summary>
public sealed record PullResponse(
    DateTimeOffset ServerTime,
    DateOnly BusinessDate,
    IReadOnlyList<BusDto> Buses,
    IReadOnlyList<OfficerDto> Officers,
    IReadOnlyList<EntryDto> Entries,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<VehicleTypeDto>? VehicleTypes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<FeeRowDto>? FeeHistory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<VehicleDto>? Vehicles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PassDto>? Passes = null);

public sealed record BusDto(Guid Id, string RegNo, int BusType, bool IsActive);

public sealed record OfficerDto(Guid Id, string Name);

/// <summary>
/// An entry as the phone stores it. <c>Shift</c> (<c>morning</c>/<c>evening</c>, v2) is set only in
/// a v2 pull; elsewhere it is null and left out, so the v1 pull and push result <c>entry</c> are unchanged.
/// </summary>
public sealed record EntryDto(
    Guid Id,
    Guid BusId,
    Guid OfficerId,
    string RegNoSnapshot,
    int BusTypeSnapshot,
    string OfficerNameSnapshot,
    int Tickets,
    long AmountPaise,
    DateOnly BusinessDate,
    DateTimeOffset DeviceCreatedAt,
    bool IsVoided,
    string? VoidReason,
    bool ClockSuspect,
    DateTimeOffset ServerReceivedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Shift = null);

/// <summary>An active vehicle in the pull (v2).</summary>
public sealed record VehicleDto(Guid Id, string RegNo, Guid VehicleTypeId, bool IsActive);

/// <summary>
/// A vehicle pass (v2): pull rows and the <c>pass</c> of a rejected pass update or void.
/// <c>FeePaise</c> is the fee charged; <c>Shift</c> is <c>morning</c> or <c>evening</c>.
/// <c>VehicleId</c> and <c>RegNoSnapshot</c> are null for a pass saved without a registration.
/// </summary>
public sealed record PassDto(
    Guid Id,
    Guid? VehicleId,
    string? RegNoSnapshot,
    Guid VehicleTypeId,
    string VehicleTypeNameSnapshot,
    long FeePaise,
    bool FeeDiffers,
    Guid OfficerId,
    string OfficerNameSnapshot,
    DateOnly BusinessDate,
    string Shift,
    DateTimeOffset DeviceCreatedAt,
    bool IsVoided,
    string? VoidReason,
    DateTimeOffset UpdatedAt);

public static class PassMapping
{
    public static PassDto ToDto(this VehiclePass p) => new(
        p.Id, p.VehicleId, p.RegNoSnapshot, p.VehicleTypeId, p.VehicleTypeNameSnapshot, FeeService.ToPaise(p.Fee), p.FeeDiffers,
        p.OfficerId, p.OfficerNameSnapshot, p.BusinessDate, Shifts.Wire(p.Shift), p.DeviceCreatedAt, p.IsVoided, p.VoidReason,
        p.UpdatedAt);
}

public static class EntryMapping
{
    public static EntryDto ToDto(this Entry e) => new(
        e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, (int)e.BusTypeSnapshot, e.OfficerNameSnapshot,
        e.Tickets, (long)(e.Amount * 100m), e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason,
        e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt);
}
