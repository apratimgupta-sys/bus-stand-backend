using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;

namespace RmcBusStand.Api.Admin;

/// <summary>
/// The admin CSV export of passes. Rows are read with a forward-only reader (one row in memory at a time) and written
/// straight to the response body, so memory stays flat however many passes the range holds. Voided passes are
/// included. The IST time is the resolved instant the business date comes from
/// (<see cref="DashboardQuery.ResolvedInstantSql"/> = <see cref="BusinessDate.ResolveInstant"/>). Free text is
/// RFC 4180 quoted and defused against spreadsheet formula injection (see <see cref="Field"/>).
/// </summary>
public sealed class PassExport
{
    public const string ContentType = "text/csv; charset=utf-8";

    public static readonly string[] Columns =
    [
        "Date", "Time (IST)", "Shift", "Registration", "Vehicle type", "Fee (₹)", "Fee differs", "Status", "Void reason", "Officer", "Pass ID",
    ];

    private const string NewLine = "\r\n";

    private readonly AppDbContext _db;
    private readonly DateTimeOffset _minDeviceTime;

    public PassExport(AppDbContext db, IOptions<EntryOptions> entryOptions)
    {
        _db = db;
        _minDeviceTime = entryOptions.Value.MinDeviceTime;
    }

    public static string FileName(DashboardFilter filter) => $"passes_{filter.From:yyyy-MM-dd}_{filter.To:yyyy-MM-dd}.csv";

    /// <summary>Rupees with exactly two decimals, invariant culture (1234.5 becomes 1234.50).</summary>
    public static string Rupees(decimal fee) => fee.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// One CSV field. A value starting with <c>= + - @</c>, tab or CR is prefixed with an apostrophe so Excel does not
    /// run it as a formula; a value with a comma, quote, CR or LF is quoted with quotes doubled (RFC 4180).
    /// </summary>
    public static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    /// <summary>Writes the BOM, the header and one record per pass (date, resolved time, id order) to <paramref name="body"/>.</summary>
    public async Task WriteAsync(Stream body, DashboardFilter filter, CancellationToken ct)
    {
        var encoding = new UTF8Encoding(false);
        await body.WriteAsync(new byte[] { 0xEF, 0xBB, 0xBF }, ct);
        await using var writer = new StreamWriter(body, encoding, 16 * 1024, leaveOpen: true) { NewLine = NewLine };
        await writer.WriteAsync(string.Join(',', Columns) + NewLine);

        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = _db.Database.GetDbConnection().CreateCommand();
            var where = DashboardQuery.PassWhere(command, filter, filter.From, filter.To);
            DashboardQuery.AddInstantParameter(command, _minDeviceTime);
            command.CommandText = $"""
                SELECT business_date,
                       to_char(({DashboardQuery.ResolvedInstantSql}) AT TIME ZONE interval '+05:30', 'HH24:MI'),
                       shift, reg_no_snapshot, vehicle_type_name_snapshot, fee, fee_differs, is_voided, void_reason,
                       officer_name_snapshot, id
                FROM vehicle_passes WHERE {where}
                ORDER BY business_date, ({DashboardQuery.ResolvedInstantSql}), id
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                await writer.WriteAsync(reader.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                await writer.WriteAsync(',');
                await writer.WriteAsync(reader.GetString(1));
                await writer.WriteAsync(',');
                await writer.WriteAsync(reader.GetInt16(2) == (short)Shift.Morning ? "Morning" : "Evening");
                await writer.WriteAsync(',');
                await writer.WriteAsync(Field(reader.IsDBNull(3) ? null : reader.GetString(3)));
                await writer.WriteAsync(',');
                await writer.WriteAsync(Field(reader.GetString(4)));
                await writer.WriteAsync(',');
                await writer.WriteAsync(Rupees(reader.GetDecimal(5)));
                await writer.WriteAsync(',');
                await writer.WriteAsync(reader.GetBoolean(6) ? "Yes" : "No");
                await writer.WriteAsync(',');
                await writer.WriteAsync(reader.GetBoolean(7) ? "Voided" : "Active");
                await writer.WriteAsync(',');
                await writer.WriteAsync(Field(reader.IsDBNull(8) ? null : reader.GetString(8)));
                await writer.WriteAsync(',');
                await writer.WriteAsync(Field(reader.GetString(9)));
                await writer.WriteAsync(',');
                await writer.WriteAsync(reader.GetGuid(10).ToString());
                await writer.WriteAsync(NewLine);
            }
            await writer.FlushAsync(ct);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }
}
