using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Data.Entities;

/// <summary>Cash deposited for one business date and shift (admin only). One per (date, shift).</summary>
public class ShiftDeposit
{
    public Guid Id { get; set; }
    public DateOnly BusinessDate { get; set; }
    public Shift Shift { get; set; } = Shift.Morning;
    public decimal Amount { get; set; }
    public decimal ExpectedAtRecording { get; set; }
    public string? Note { get; set; }
    public Guid RecordedByUserId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
