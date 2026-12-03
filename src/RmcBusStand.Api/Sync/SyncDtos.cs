using System.Text.Json.Serialization;
using RmcBusStand.Api.Data.Entities;

namespace RmcBusStand.Api.Sync;

/// <summary>Body of <c>POST /api/sync/push</c>. Null lists are treated as empty.</summary>
public sealed record PushRequest(
    string? DeviceId,
    List<PushOfficer>? Officers,
    List<PushBus>? Buses,
    List<PushEntry>? Entries);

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

/// <summary>One result per pushed item, in request order (officers, then buses, then entries).</summary>
public sealed record PushResponse(IReadOnlyList<ItemResult> Results);

/// <summary><c>Entry</c> is the current server entry, sent with a rejected update or void when the entry exists.</summary>
public sealed record ItemResult(
    Guid Id,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CanonicalId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntryDto? Entry = null)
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

/// <summary>Body of <c>GET /api/sync/pull</c>: the counter phone's cache refresh.</summary>
public sealed record PullResponse(
    DateTimeOffset ServerTime,
    DateOnly BusinessDate,
    IReadOnlyList<BusDto> Buses,
    IReadOnlyList<OfficerDto> Officers,
    IReadOnlyList<EntryDto> Entries);

public sealed record BusDto(Guid Id, string RegNo, int BusType, bool IsActive);

public sealed record OfficerDto(Guid Id, string Name);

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
    DateTimeOffset UpdatedAt);

public static class EntryMapping
{
    public static EntryDto ToDto(this Entry e) => new(
        e.Id, e.BusId, e.OfficerId, e.RegNoSnapshot, (int)e.BusTypeSnapshot, e.OfficerNameSnapshot,
        e.Tickets, (long)(e.Amount * 100m), e.BusinessDate, e.DeviceCreatedAt, e.IsVoided, e.VoidReason,
        e.ClockSuspect, e.ServerReceivedAt, e.UpdatedAt);
}
