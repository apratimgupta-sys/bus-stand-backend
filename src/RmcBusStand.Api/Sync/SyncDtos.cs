using System.Text.Json.Serialization;

namespace RmcBusStand.Api.Sync;

/// <summary>Body of <c>POST /api/sync/push</c>. Null lists are treated as empty.</summary>
public sealed record PushRequest(
    string? DeviceId,
    List<PushOfficer>? Officers,
    List<PushBus>? Buses,
    List<PushEntry>? Entries);

public sealed record PushOfficer(Guid Id, string? Name, DateTimeOffset? CreatedAt);

public sealed record PushBus(Guid Id, string? RegNo, int? BusType, DateTimeOffset? CreatedAt);

/// <summary><c>Op</c> is <c>create</c>, <c>update</c> or <c>void</c>; the other fields apply per op.</summary>
public sealed record PushEntry(
    string? Op,
    Guid Id,
    Guid? BusId,
    Guid? OfficerId,
    int? Tickets,
    long? AmountPaise,
    DateTimeOffset? DeviceCreatedAt,
    string? VoidReason);

/// <summary>One result per pushed item, in request order (officers, then buses, then entries).</summary>
public sealed record PushResponse(IReadOnlyList<ItemResult> Results);

public sealed record ItemResult(
    Guid Id,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CanonicalId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code)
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
