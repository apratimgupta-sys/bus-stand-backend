namespace RmcBusStand.Api.Fees;

public sealed record VehicleTypeDto(Guid Id, string Name, int SortOrder, bool IsActive);

/// <summary>One fee-history row. <c>FeePaise</c> is integer paise.</summary>
public sealed record FeeRowDto(
    Guid Id,
    Guid VehicleTypeId,
    long FeePaise,
    DateOnly EffectiveFrom,
    string ChangedByRole,
    string? OfficerName,
    string? Reason,
    DateTimeOffset CreatedAt);

public sealed record FeesResponse(IReadOnlyList<VehicleTypeDto> Types, IReadOnlyList<FeeRowDto> History);

/// <summary>All fields are nullable so a missing value is a VALIDATION error rather than a binding failure.</summary>
public sealed record ChangeFeeRequest(Guid? VehicleTypeId, long? FeePaise, string? EffectiveFrom, string? Reason, Guid? OfficerId);

public sealed record CreateVehicleTypeRequest(string? Name, long? FeePaise, Guid? OfficerId);

public sealed record SetActiveRequest(bool? IsActive, Guid? OfficerId);

/// <summary>The new type with its first fee row.</summary>
public sealed record CreatedVehicleTypeDto(Guid Id, string Name, int SortOrder, bool IsActive, FeeRowDto Fee);

public static class FeeMappings
{
    public static VehicleTypeDto ToDto(this Data.Entities.VehicleType t) => new(t.Id, t.Name, t.SortOrder, t.IsActive);

    public static FeeRowDto ToDto(this Data.Entities.VehicleFee f) => new(
        f.Id, f.VehicleTypeId, FeeService.ToPaise(f.Fee), f.EffectiveFrom, f.ChangedByRole,
        f.OfficerNameSnapshot, f.Reason, f.CreatedAt);
}
