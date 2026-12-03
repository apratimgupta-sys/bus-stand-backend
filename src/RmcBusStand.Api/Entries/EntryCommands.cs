using RmcBusStand.Api.Data.Entities;

namespace RmcBusStand.Api.Entries;

public record EntryCreate(
    Guid Id, Guid BusId, Guid OfficerId, int Tickets, long AmountPaise, DateTimeOffset DeviceCreatedAt, string DeviceId);

/// <summary>Fields left null are not changed.</summary>
public record EntryChange(Guid? BusId, int? Tickets, long? AmountPaise);

public record Actor(Role Role, string? DeviceId, string? OfficerName);

public enum WriteStatus
{
    Accepted,
    Duplicate,
    Rejected,
}

/// <summary><c>Code</c> is set only when <c>Status</c> is <c>Rejected</c> (DAY_LOCKED, VALIDATION, NOT_FOUND).</summary>
public record WriteResult(WriteStatus Status, string? Code)
{
    public static readonly WriteResult Accepted = new(WriteStatus.Accepted, null);
    public static readonly WriteResult Duplicate = new(WriteStatus.Duplicate, null);

    public static WriteResult Rejected(string code) => new(WriteStatus.Rejected, code);
}
