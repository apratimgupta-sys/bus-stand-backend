using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Fees;

namespace RmcBusStand.Api.Admin;

/// <summary>
/// The admin dashboard summary. Every total is computed in Postgres: GROUP BY (date, shift) for the series, the KPIs and
/// the shift pass totals (an index-only scan of ix_vehicle_passes_live_business_date_shift when no type or officer
/// filter is on), GROUP BY IST hour for the busy hours, GROUP BY (type, officer) for the by-type and by-officer
/// tables, the same GROUP BY (date, shift) for the previous period, and the voids, fee-differs and latest issues from
/// the partial index ix_vehicle_passes_issues. The hour is kept out of the (date, shift) grouping because the planner
/// cannot estimate its few distinct values and then refuses a parallel or hashed plan. Expected cash and
/// deposits come from <see cref="ShiftSummaryQuery"/>, fed with the pass totals already read when no type or
/// officer filter is on. Voided passes are left out of every total and counted as issues.
/// </summary>
public sealed class DashboardQuery
{
    public const int MaxIssues = 20;

    /// <summary>
    /// SQL mirror of <see cref="BusinessDate.ResolveInstant"/> over a <c>vehicle_passes</c> row (device time, server
    /// receive time as "now"): the server receive time when the device clock was reset (before
    /// <c>@min_device_time</c>) or more than 5 minutes ahead, otherwise the device time. The writer only ever takes
    /// the server time for a clock_suspect row, so testing <c>clock_suspect</c> first is equivalent and cheap.
    /// </summary>
    public const string ResolvedInstantSql =
        "CASE WHEN clock_suspect AND (device_created_at < @min_device_time OR device_created_at - server_received_at > interval '5 minutes') " +
        "THEN server_received_at ELSE device_created_at END";

    /// <summary>
    /// The IST hour (0-23) of <see cref="ResolvedInstantSql"/>. IST is a fixed UTC+05:30 with no DST, as in
    /// <see cref="BusinessDate"/> and <see cref="Shifts"/>; the fixed interval offset equals 'Asia/Kolkata' and skips the
    /// time-zone lookup per row.
    /// </summary>
    public const string IstHourSql = "date_part('hour', (" + ResolvedInstantSql + ") AT TIME ZONE interval '+05:30')::int";

    private static readonly TimeSpan Ist = new(5, 30, 0);

    private readonly AppDbContext _db;
    private readonly ShiftSummaryQuery _shifts;
    private readonly DateTimeOffset _minDeviceTime;

    public DashboardQuery(AppDbContext db, ShiftSummaryQuery shifts, IOptions<EntryOptions> entryOptions)
    {
        _db = db;
        _shifts = shifts;
        _minDeviceTime = entryOptions.Value.MinDeviceTime;
    }

    /// <summary>
    /// The WHERE clause (without the keyword) selecting the passes of <paramref name="filter"/> between
    /// <paramref name="from"/> and <paramref name="to"/> (business dates, both inclusive), voided included; adds its
    /// parameters (<c>@from</c>, <c>@to</c>, <c>@types</c>, <c>@shift</c>, <c>@officers</c>) to <paramref name="command"/>.
    /// </summary>
    public static string PassWhere(DbCommand command, DashboardFilter filter, DateOnly from, DateOnly to)
    {
        var clauses = new List<string> { "business_date BETWEEN @from AND @to" };
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Date) { Value = from });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Date) { Value = to });
        if (filter.VehicleTypeIds.Count > 0)
        {
            clauses.Add("vehicle_type_id = ANY(@types)");
            command.Parameters.Add(new NpgsqlParameter("types", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = filter.VehicleTypeIds.ToArray() });
        }
        if (filter.Shift is { } shift)
        {
            clauses.Add("shift = @shift");
            command.Parameters.Add(new NpgsqlParameter("shift", NpgsqlDbType.Smallint) { Value = (short)shift });
        }
        if (filter.OfficerIds.Count > 0)
        {
            clauses.Add("officer_id = ANY(@officers)");
            command.Parameters.Add(new NpgsqlParameter("officers", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = filter.OfficerIds.ToArray() });
        }
        return string.Join(" AND ", clauses);
    }

    /// <summary>Adds <c>@min_device_time</c> (config <c>Entries:MinDeviceTime</c>), used by <see cref="ResolvedInstantSql"/>.</summary>
    public static void AddInstantParameter(DbCommand command, DateTimeOffset minDeviceTime) =>
        command.Parameters.Add(new NpgsqlParameter("min_device_time", NpgsqlDbType.TimestampTz) { Value = minDeviceTime.ToUniversalTime() });

    private void AddInstantParameter(DbCommand command) => AddInstantParameter(command, _minDeviceTime);

    public async Task<DashboardResponse> GetAsync(DashboardFilter filter, DashboardRange range, CancellationToken ct)
    {
        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            // One snapshot for every statement (a sync push in between must not make the parts of the answer disagree).
            // The raw commands and EF's ShiftSummaryQuery both run on this connection, so they join the transaction.
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            var unfiltered = filter.VehicleTypeIds.Count == 0 && filter.OfficerIds.Count == 0;
            var hasPrevious = range.PreviousFrom is not null && range.PreviousTo is not null;

            var cells = await DayShiftAsync(filter, range.From, range.To, ct);
            var hourCells = await HoursAsync(filter, range, ct);
            var groups = await TypeOfficerAsync(filter, range, ct);
            var previousCells = hasPrevious ? await DayShiftAsync(filter, range.PreviousFrom!.Value, range.PreviousTo!.Value, ct) : [];
            var (voids, feeDiffers, previousVoids, previousFeeDiffers) = await IssueCountsAsync(filter, range, ct);
            var issues = await IssuesAsync(filter, range, ct);

            // Deposits ignore the type and officer filters: reuse the pass totals just read only when those are off.
            var shiftRows = await _shifts.SummaryForRangeAsync(range.From, range.To, filter.Shift, ct, unfiltered ? FeesByShift(cells) : null);
            var previousShiftRows = hasPrevious
                ? await _shifts.SummaryForRangeAsync(range.PreviousFrom!.Value, range.PreviousTo!.Value, filter.Shift, ct,
                    unfiltered ? FeesByShift(previousCells) : null)
                : [];

            var kpis = Kpis(cells, voids, feeDiffers, shiftRows);
            var previousKpis = hasPrevious ? Kpis(previousCells, previousVoids, previousFeeDiffers, previousShiftRows) : DashboardKpis.Zero;

            var byBucket = cells
                .GroupBy(c => DashboardRange.BucketStart(c.Date, range.Bucket))
                .ToDictionary(g => g.Key, g => (Collection: g.Sum(c => c.Collection), Passes: g.Sum(c => c.Passes)));
            var series = range.BucketStarts().Select(start =>
            {
                var (collection, passes) = byBucket.GetValueOrDefault(start);
                return new DashboardSeriesPoint(start, FeeService.ToPaise(collection), passes);
            }).ToList();

            var byHour = Enumerable.Range(0, 24).Select(h =>
            {
                var (passes, collection) = hourCells.GetValueOrDefault(h);
                return new DashboardHourRow(h, passes, FeeService.ToPaise(collection));
            }).ToList();

            var byType = Named(groups, g => g.TypeId, g => g.TypeName)
                .Select(x => new DashboardTypeRow(x.Id, x.Name, x.Passes, x.CollectionPaise)).ToList();
            var byOfficer = Named(groups, g => g.OfficerId, g => g.OfficerName)
                .Select(x => new DashboardOfficerRow(x.Id, x.Name, x.Passes, x.CollectionPaise)).ToList();

            var deposits = shiftRows.Reverse().Select(r => new DashboardDepositRow(
                r.Date, r.Row.Shift, r.Row.ExpectedPaise, r.Row.Deposit?.AmountPaise, r.Row.DifferencePaise)).ToList();

            return new DashboardResponse(
                range.From, range.To, DashboardRange.Wire(range.Bucket),
                hasPrevious ? new DashboardPeriod(range.PreviousFrom!.Value, range.PreviousTo!.Value) : null,
                _shifts.TicketsIncluded, kpis, previousKpis, series, byType, byHour, byOfficer, deposits, issues);
            // (disposing the transaction without a commit rolls back: nothing was written)
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private static IReadOnlyDictionary<(DateOnly, Shift), decimal> FeesByShift(IEnumerable<Cell> cells) =>
        cells.GroupBy(c => (c.Date, c.Shift)).ToDictionary(g => g.Key, g => g.Sum(c => c.Collection));

    private static DashboardKpis Kpis(IReadOnlyList<Cell> cells, int voids, int feeDiffers, IReadOnlyList<DatedShiftSummaryRow> shiftRows)
    {
        var deposited = shiftRows.Where(r => r.Row.Deposit is not null).ToList();
        return new DashboardKpis(
            FeeService.ToPaise(cells.Sum(c => c.Collection)),
            cells.Sum(c => c.Passes),
            deposited.Sum(r => r.Row.Deposit!.AmountPaise),
            shiftRows.Sum(r => r.Row.ExpectedPaise),
            deposited.Sum(r => r.Row.DifferencePaise!.Value),
            // A shift with nothing to deposit (no passes, or one that has not started) is not "not deposited".
            shiftRows.Count(r => r.Row.Deposit is null && r.Row.ExpectedPaise > 0),
            voids,
            feeDiffers,
            shiftRows.Sum(r => r.Row.TicketsPaise));
    }

    /// <summary>
    /// Sums the (type, officer) groups per type or per officer. A renamed type or officer has several snapshot names;
    /// the one received last wins. Sorted by collection, highest first (then name, then id).
    /// </summary>
    private static IEnumerable<(Guid Id, string Name, int Passes, long CollectionPaise)> Named(
        IEnumerable<Group> groups, Func<Group, Guid> id, Func<Group, string> name) =>
        groups.GroupBy(id)
            .Select(g => (
                Id: g.Key,
                Name: name(g.MaxBy(x => x.Latest)!),
                Passes: g.Sum(x => x.Passes),
                CollectionPaise: FeeService.ToPaise(g.Sum(x => x.Collection))))
            .OrderByDescending(x => x.CollectionPaise).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id);

    /// <summary>Non-voided passes of one (date, shift).</summary>
    /// <summary>A command on the context's connection, inside its current transaction (the dashboard's snapshot) when there is one.</summary>
    private DbCommand NewCommand()
    {
        var command = _db.Database.GetDbConnection().CreateCommand();
        command.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
        return command;
    }

    private sealed record Cell(DateOnly Date, Shift Shift, int Passes, decimal Collection);

    /// <summary>Non-voided passes of one (type, type name, officer, officer name).</summary>
    private sealed record Group(Guid TypeId, string TypeName, Guid OfficerId, string OfficerName, int Passes, decimal Collection, DateTimeOffset Latest);

    private async Task<List<Cell>> DayShiftAsync(DashboardFilter filter, DateOnly from, DateOnly to, CancellationToken ct)
    {
        await using var command = NewCommand();
        var where = PassWhere(command, filter, from, to);
        command.CommandText = $"""
            SELECT business_date, shift, count(*)::int, sum(fee)
            FROM vehicle_passes WHERE {where} AND NOT is_voided
            GROUP BY 1, 2
            """;
        var cells = new List<Cell>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            cells.Add(new Cell(reader.GetFieldValue<DateOnly>(0), (Shift)reader.GetInt16(1), reader.GetInt32(2), reader.GetDecimal(3)));
        return cells;
    }

    /// <summary>Non-voided passes per IST hour of the resolved instant (hours without passes are absent).</summary>
    private async Task<Dictionary<int, (int Passes, decimal Collection)>> HoursAsync(DashboardFilter filter, DashboardRange range, CancellationToken ct)
    {
        await using var command = NewCommand();
        var where = PassWhere(command, filter, range.From, range.To);
        AddInstantParameter(command);
        command.CommandText = $"""
            SELECT {IstHourSql}, count(*)::int, sum(fee)
            FROM vehicle_passes WHERE {where} AND NOT is_voided
            GROUP BY 1
            """;
        var hours = new Dictionary<int, (int, decimal)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            hours[reader.GetInt32(0)] = (reader.GetInt32(1), reader.GetDecimal(2));
        return hours;
    }

    private async Task<List<Group>> TypeOfficerAsync(DashboardFilter filter, DashboardRange range, CancellationToken ct)
    {
        await using var command = NewCommand();
        var where = PassWhere(command, filter, range.From, range.To);
        // Snapshot names are taken when the server writes the pass, so the latest name is the latest received.
        command.CommandText = $"""
            SELECT vehicle_type_id, vehicle_type_name_snapshot, officer_id, officer_name_snapshot,
                   count(*)::int, sum(fee), max(server_received_at)
            FROM vehicle_passes WHERE {where} AND NOT is_voided
            GROUP BY 1, 2, 3, 4
            """;
        var groups = new List<Group>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            groups.Add(new Group(
                reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetDecimal(5), reader.GetFieldValue<DateTimeOffset>(6)));
        }
        return groups;
    }

    /// <summary>Voids and (non-voided) fee-differs passes in the range and in the previous period.</summary>
    private async Task<(int Voids, int FeeDiffers, int PreviousVoids, int PreviousFeeDiffers)> IssueCountsAsync(
        DashboardFilter filter, DashboardRange range, CancellationToken ct)
    {
        await using var command = NewCommand();
        var where = PassWhere(command, filter, range.PreviousFrom ?? range.From, range.To);
        command.Parameters.Add(new NpgsqlParameter("current_from", NpgsqlDbType.Date) { Value = range.From });
        // (is_voided OR fee_differs) matches the partial index ix_vehicle_passes_issues.
        command.CommandText = $"""
            SELECT count(*) FILTER (WHERE is_voided AND business_date >= @current_from)::int,
                   count(*) FILTER (WHERE fee_differs AND NOT is_voided AND business_date >= @current_from)::int,
                   count(*) FILTER (WHERE is_voided AND business_date < @current_from)::int,
                   count(*) FILTER (WHERE fee_differs AND NOT is_voided AND business_date < @current_from)::int
            FROM vehicle_passes WHERE {where} AND (is_voided OR fee_differs)
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    private async Task<List<DashboardIssueRow>> IssuesAsync(DashboardFilter filter, DashboardRange range, CancellationToken ct)
    {
        await using var command = NewCommand();
        var where = PassWhere(command, filter, range.From, range.To);
        AddInstantParameter(command);
        command.CommandText = $"""
            SELECT id, business_date, {ResolvedInstantSql} AS instant, reg_no_snapshot, vehicle_type_name_snapshot,
                   is_voided, fee, officer_name_snapshot
            FROM vehicle_passes WHERE {where} AND (is_voided OR fee_differs)
            ORDER BY instant DESC, id DESC
            LIMIT {MaxIssues}
            """;
        var rows = new List<DashboardIssueRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var instant = reader.GetFieldValue<DateTimeOffset>(2).ToOffset(Ist);
            rows.Add(new DashboardIssueRow(
                reader.GetGuid(0),
                reader.GetFieldValue<DateOnly>(1),
                instant.ToString("HH:mm", CultureInfo.InvariantCulture),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetBoolean(5) ? "void" : "feeDiffers",
                FeeService.ToPaise(reader.GetDecimal(6)),
                reader.GetString(7)));
        }
        return rows;
    }
}
