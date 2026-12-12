using System.Net;
using System.Text;
using RmcBusStand.Api.Admin;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Admin;

/// <summary>Pure CSV writing rules of the pass export (RFC 4180 quoting, formula-injection guard).</summary>
public class PassExportCsvTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("line1\r\nline2", "\"line1\r\nline2\"")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+91", "'+91")]
    [InlineData("-5", "'-5")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tx", "'\tx")]
    [InlineData("=a,b", "\"'=a,b\"")]
    [InlineData("a=b", "a=b")]
    public void Field_is_escaped_and_neutralised(string value, string expected) =>
        Assert.Equal(expected, PassExport.Field(value));

    [Fact]
    public void A_leading_carriage_return_is_neutralised_and_quoted() =>
        Assert.Equal("\"'\rx\"", PassExport.Field("\rx"));

    [Theory]
    [InlineData(1234.5, "1234.50")]
    [InlineData(50, "50.00")]
    [InlineData(0.05, "0.05")]
    [InlineData(1234567.89, "1234567.89")]
    public void Fee_is_rupees_with_two_decimals_in_any_culture(double fee, string expected)
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal(expected, PassExport.Rupees((decimal)fee));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = old;
        }
    }
}

[Collection(PostgresCollection.Name)]
public class PassExportTests : DashboardTestBase
{
    private const string Header = "Date,Time (IST),Shift,Registration,Vehicle type,Fee (₹),Fee differs,Status,Void reason,Officer,Pass ID";

    public PassExportTests(PostgresFixture postgres) : base(postgres, ticketEntries: true)
    {
    }

    private async Task<(string Text, HttpResponseMessage Response)> ExportAsync(string query)
    {
        var response = await AdminGetAsync($"/api/admin/passes/export?{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return (new UTF8Encoding(false).GetString(bytes), response);
    }

    private async Task<List<string[]>> RowsAsync(string query)
    {
        var (text, _) = await ExportAsync(query);
        Assert.StartsWith("﻿", text);
        return ParseCsv(text.TrimStart('﻿'));
    }

    /// <summary>A small RFC 4180 reader: quoted fields, doubled quotes, CRLF or LF records.</summary>
    private static List<string[]> ParseCsv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { i++; EndRow(); }
            else if (c == '\n') EndRow();
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) EndRow();
        return rows;

        void EndRow()
        {
            row.Add(field.ToString());
            field.Clear();
            rows.Add(row.ToArray());
            row.Clear();
        }
    }

    [Fact]
    public async Task Response_has_bom_csv_content_type_and_attachment_filename()
    {
        var s = await SeedScenarioAsync();

        var (text, response) = await ExportAsync(s.Range);

        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal($"passes_{s.D0:yyyy-MM-dd}_{s.D2:yyyy-MM-dd}.csv", response.Content.Headers.ContentDisposition.FileName!.Trim('"'));
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        Assert.StartsWith("﻿" + Header + "\r\n", text);
    }

    [Fact]
    public async Task Header_row_is_exact()
    {
        var s = await SeedScenarioAsync();

        var rows = await RowsAsync(s.Range);

        Assert.Equal(Header.Split(','), rows[0]);
        Assert.Equal(11, rows[0].Length);
    }

    [Fact]
    public async Task Rows_cover_every_pass_including_voided_ordered_by_date_then_resolved_time()
    {
        var s = await SeedScenarioAsync();

        var rows = (await RowsAsync(s.Range)).Skip(1).ToList();

        Assert.Equal(9, rows.Count);
        var d0 = $"{s.D0:yyyy-MM-dd}";
        var d2 = $"{s.D2:yyyy-MM-dd}";
        Assert.Equal(
            [
                (d0, "09:10"), (d0, "10:30"), (d0, "11:00"), (d0, "15:00"), (d0, "18:45"),
                (d2, "07:05"), (d2, "08:40"), (d2, "20:00"), (d2, "21:15"),
            ],
            rows.Select(r => (r[0], r[1])).ToList());
    }

    [Fact]
    public async Task Time_comes_from_the_resolved_instant_for_clock_suspect_passes()
    {
        var s = await SeedScenarioAsync();

        var rows = (await RowsAsync(s.Range)).Skip(1).ToList();

        // device clock lagging (received days later) keeps the device time; reset device clock uses the server time
        Assert.Equal("08:40", rows.Single(r => r[0] == $"{s.D2:yyyy-MM-dd}" && r[3] == s.BikeReg && r[5] == "10.00")[1]);
        Assert.Equal("21:15", rows.Single(r => r[0] == $"{s.D2:yyyy-MM-dd}" && r[3] == s.TempoReg && r[5] == "20.00")[1]);
    }

    [Fact]
    public async Task Row_values_follow_the_pass()
    {
        var s = await SeedScenarioAsync();

        var rows = (await RowsAsync(s.Range)).Skip(1).ToList();

        var differs = rows.Single(r => r[10] == s.FeeDiffersPass.ToString());
        Assert.Equal(
            [$"{s.D0:yyyy-MM-dd}", "18:45", "Evening", s.TempoReg, "Tempo", "25.00", "Yes", "Active", "", s.OfficerAName, s.FeeDiffersPass.ToString()],
            differs);
    }

    [Fact]
    public async Task Voided_row_has_status_and_reason()
    {
        var s = await SeedScenarioAsync();

        var voided = (await RowsAsync(s.Range)).Skip(1).Single(r => r[10] == s.VoidPass.ToString());

        Assert.Equal("Voided", voided[7]);
        Assert.Equal("seed", voided[8]);
        Assert.Equal("Morning", voided[2]);
        Assert.Equal("10.00", voided[5]);
        Assert.Equal("No", voided[6]);
    }

    [Fact]
    public async Task A_pass_without_a_registration_has_an_empty_registration_cell()
    {
        var day = NewBlock().AddDays(6);
        var officer = await SeedOfficerAsync();
        var id = await SeedPassAsync(null, officer, day, 5_000, Shift.Morning, typeId: VehicleSeed.Car);

        var row = (await RowsAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}")).Skip(1).Single(r => r[10] == id.ToString());

        Assert.Equal(("", "Car", "50.00"), (row[3], row[4], row[5]));
    }

    [Fact]
    public async Task Fee_of_1234_50_rupees_is_written_with_two_decimals()
    {
        var day = NewDay();
        var (v, reg) = await SeedVehicleAsync();
        var officer = await SeedOfficerAsync();
        await SeedPassAsync(v, officer, day, 123_450);

        var rows = (await RowsAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}")).Skip(1).ToList();

        var row = Assert.Single(rows);
        Assert.Equal(reg, row[3]);
        Assert.Equal("1234.50", row[5]);
    }

    [Fact]
    public async Task User_entered_text_is_csv_escaped_and_formula_injection_is_neutralised()
    {
        var day = NewDay();
        var officer = await SeedOfficerAsync();
        var (v1, _) = await SeedVehicleAsync(regNo: "=HYPERLINK(\"http://x\",\"y\")");
        var (v2, _) = await SeedVehicleAsync(regNo: "A,B \"C\"\nD");
        var (v3, _) = await SeedVehicleAsync(regNo: "+91 SAFE");
        var p1 = await SeedPassAsync(v1, officer, day, 1_000, at: AtIst(day, 9, 0));
        var p2 = await SeedPassAsync(v2, officer, day, 1_000, at: AtIst(day, 10, 0), voided: true);
        var p3 = await SeedPassAsync(v3, officer, day, 1_000, at: AtIst(day, 11, 0));
        await using (var db = Postgres.CreateDbContext())
        {
            foreach (var (id, reason) in new[] { (p1, "@cmd"), (p2, "wrong, \"plate\"\nretyped"), (p3, "-1") })
            {
                var pass = await db.VehiclePasses.FindAsync(id);
                pass!.IsVoided = true;
                pass.VoidReason = reason;
            }
            await db.SaveChangesAsync();
        }

        var (text, _) = await ExportAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        var rows = ParseCsv(text.TrimStart('﻿')).Skip(1).ToList();

        Assert.Equal(3, rows.Count);
        Assert.Equal("'=HYPERLINK(\"http://x\",\"y\")", rows[0][3]);
        Assert.Equal("'@cmd", rows[0][8]);
        Assert.Equal("A,B \"C\"\nD", rows[1][3]);
        Assert.Equal("wrong, \"plate\"\nretyped", rows[1][8]);
        Assert.Equal("'+91 SAFE", rows[2][3]);
        Assert.Equal("'-1", rows[2][8]);
        Assert.Contains("\"A,B \"\"C\"\"\nD\"", text); // quoted on the wire with doubled quotes
        Assert.Equal(11, rows.Max(r => r.Length));
        Assert.Equal(11, rows.Min(r => r.Length));
    }

    [Fact]
    public async Task Filters_apply()
    {
        var s = await SeedScenarioAsync();
        Guid typeId;
        await using (var db = Postgres.CreateDbContext())
            typeId = db.VehiclePasses.Single(p => p.Id == s.FeeDiffersPass).VehicleTypeId;

        var byOfficerB = (await RowsAsync($"{s.Range}&officerId={s.OfficerB}")).Skip(1).ToList();
        var evening = (await RowsAsync($"{s.Range}&shift=evening")).Skip(1).ToList();
        var tempoMorning = (await RowsAsync($"{s.Range}&shift=morning&vehicleTypeId={typeId}")).Skip(1).ToList();
        var oneDay = (await RowsAsync($"from={s.D2:yyyy-MM-dd}&to={s.D2:yyyy-MM-dd}")).Skip(1).ToList();

        Assert.Equal(4, byOfficerB.Count);
        Assert.All(byOfficerB, r => Assert.Equal(s.OfficerBName, r[9]));
        Assert.Equal(4, evening.Count);
        Assert.All(evening, r => Assert.Equal("Evening", r[2]));
        var tempo = Assert.Single(tempoMorning);
        Assert.Equal("Tempo", tempo[4]);
        Assert.Equal(4, oneDay.Count);
    }

    [Fact]
    public async Task An_empty_range_still_has_the_header()
    {
        var s = await SeedScenarioAsync();

        var (text, _) = await ExportAsync($"from={s.D1:yyyy-MM-dd}&to={s.D1:yyyy-MM-dd}");

        Assert.Equal("﻿" + Header + "\r\n", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("from=2058-01-05")]
    [InlineData("from=05-01-2058&to=2058-01-06")]
    [InlineData("from=2058-01-06&to=2058-01-05")]
    [InlineData("from=2058-01-01&to=2060-01-02")] // after today (IST)
    [InlineData("from=2019-12-31&to=2020-01-02")]
    [InlineData("from=2058-01-01&to=2059-01-05")] // 370 days
    [InlineData("from=2058-01-01&to=2058-01-02&shift=night")]
    [InlineData("from=2058-01-01&to=2058-01-02&vehicleTypeId=nope")]
    [InlineData("from=2058-01-01&to=2058-01-02&vehicleTypeId=00000000-0000-0000-0000-000000000001")]
    [InlineData("from=2058-01-01&to=2058-01-02&officerId=00000000-0000-0000-0000-000000000001")]
    public async Task Bad_range_or_filter_is_400_validation(string query)
    {
        var response = await AdminGetAsync($"/api/admin/passes/export?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION", await CodeAsync(response));
    }

    [Fact]
    public async Task Officer_is_forbidden()
    {
        var response = await OfficerSendAsync(HttpMethod.Get, "/api/admin/passes/export?from=2058-01-01&to=2058-01-02");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_is_unauthorized()
    {
        var response = await Client.GetAsync("/api/admin/passes/export?from=2058-01-01&to=2058-01-02");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_large_range_streams_every_row_in_order()
    {
        var day = NewDay();
        var (v, _) = await SeedVehicleAsync();
        var officer = await SeedOfficerAsync();
        await using (var db = Postgres.CreateDbContext())
        {
            var vehicle = await db.Vehicles.FindAsync(v);
            var off = await db.Officers.FindAsync(officer);
            var type = await db.VehicleTypes.FindAsync(vehicle!.VehicleTypeId);
            var start = AtIst(day, 6, 0);
            for (var i = 0; i < 6_000; i++)
            {
                var when = start.AddSeconds(i * 3);
                db.VehiclePasses.Add(new RmcBusStand.Api.Data.Entities.VehiclePass
                {
                    Id = Guid.CreateVersion7(), VehicleId = v, RegNoSnapshot = vehicle.RegNo, VehicleTypeId = type!.Id,
                    VehicleTypeNameSnapshot = type.Name, Fee = 50, OfficerId = officer, OfficerNameSnapshot = off!.Name,
                    BusinessDate = day, Shift = Shift.Morning, DeviceCreatedAt = when, ServerReceivedAt = when, DeviceId = "d",
                    UpdatedAt = when,
                });
            }
            await db.SaveChangesAsync();
        }

        var rows = (await RowsAsync($"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}")).Skip(1).ToList();

        Assert.Equal(6_000, rows.Count);
        Assert.Equal(rows.Select(r => r[1]).OrderBy(x => x, StringComparer.Ordinal), rows.Select(r => r[1]));
    }
}
