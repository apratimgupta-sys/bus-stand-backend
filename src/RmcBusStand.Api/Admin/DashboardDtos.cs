namespace RmcBusStand.Api.Admin;

// Wire shape of GET /api/admin/dashboard (sync-contract §7.4). Money is integer paise; dates are business dates.

public sealed record DashboardPeriod(DateOnly From, DateOnly To);

/// <summary>
/// Pass figures (<c>CollectionPaise</c>, <c>Passes</c>, <c>Voids</c>, <c>FeeDiffers</c>) follow every filter; the deposit
/// figures (<c>DepositedPaise</c>, <c>ExpectedPaise</c>, <c>DifferencePaise</c>, <c>ShiftsNotDeposited</c>) and
/// <c>TicketsPaise</c> follow only the shift filter.
/// </summary>
public sealed record DashboardKpis(
    long CollectionPaise,
    int Passes,
    long DepositedPaise,
    long ExpectedPaise,
    long DifferencePaise,
    int ShiftsNotDeposited,
    int Voids,
    int FeeDiffers,
    long TicketsPaise)
{
    public static readonly DashboardKpis Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record DashboardSeriesPoint(DateOnly Start, long CollectionPaise, int Passes);

public sealed record DashboardTypeRow(Guid VehicleTypeId, string Name, int Passes, long CollectionPaise);

public sealed record DashboardHourRow(int Hour, int Passes, long CollectionPaise);

public sealed record DashboardOfficerRow(Guid OfficerId, string Name, int Passes, long CollectionPaise);

/// <summary><c>DepositedPaise</c> and <c>DifferencePaise</c> are null when the shift has no deposit.</summary>
public sealed record DashboardDepositRow(DateOnly Date, string Shift, long ExpectedPaise, long? DepositedPaise, long? DifferencePaise);

/// <summary><c>Time</c> is HH:mm IST of the resolved instant; <c>Kind</c> is "void" or "feeDiffers".</summary>
public sealed record DashboardIssueRow(
    Guid PassId,
    DateOnly Date,
    string Time,
    string? RegNo,
    string Type,
    string Kind,
    long FeePaise,
    string Officer);

public sealed record DashboardResponse(
    DateOnly From,
    DateOnly To,
    string Bucket,
    DashboardPeriod? Previous,
    bool TicketsIncluded,
    DashboardKpis Kpis,
    DashboardKpis PreviousKpis,
    IReadOnlyList<DashboardSeriesPoint> Series,
    IReadOnlyList<DashboardTypeRow> ByType,
    IReadOnlyList<DashboardHourRow> ByHour,
    IReadOnlyList<DashboardOfficerRow> ByOfficer,
    IReadOnlyList<DashboardDepositRow> Deposits,
    IReadOnlyList<DashboardIssueRow> Issues);
