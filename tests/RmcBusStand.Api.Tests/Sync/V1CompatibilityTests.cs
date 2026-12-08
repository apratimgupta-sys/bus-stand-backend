using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RmcBusStand.Api.Data.Entities;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Tests.Infrastructure;
using Xunit;

namespace RmcBusStand.Api.Tests.Sync;

/// <summary>
/// The counter phone (v1) must keep working unchanged after the v2 additions. These tests replay
/// requests from PushTests / PullTests and compare the raw JSON text, byte for byte, with what the
/// v1 server answered (recorded before the v2 change).
/// </summary>
[Collection(PostgresCollection.Name)]
public class V1CompatibilityTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Tokens(string AccessToken);

    private readonly PostgresFixture _postgres;
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;
    private string? _token;

    public V1CompatibilityTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _factory = new ApiFactory(postgres.ConnectionString);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task V1_push_results_unchanged()
    {
        var suffix = Suffix();
        var (officerId, busId, entryId) = (NewId(), NewId(), NewId());
        var (otherBus, lockedEntry, badEntry, unknownEntry, blankOfficer) = (NewId(), NewId(), NewId(), NewId(), NewId());
        var now = _factory.Clock.UtcNow;
        var yesterday = now.AddDays(-1);

        // PushTests.New_bus_officer_and_entry_are_all_accepted
        var first = $$"""
            {"deviceId":"device-1",
             "officers":[{"id":"{{officerId}}","name":"  Rakesh Kumar {{suffix}} ","createdAt":"2026-12-03T10:00:00+00:00"}],
             "buses":[{"id":"{{busId}}","regNo":" JH01 AB-{{suffix}}  ","busType":2,"createdAt":"2026-12-03T10:00:00+00:00"}],
             "entries":[{"op":"create","id":"{{entryId}}","busId":"{{busId}}","officerId":"{{officerId}}","tickets":42,"amountPaise":1260000,"deviceCreatedAt":"2026-12-03T10:00:00+00:00"},
                        {"op":"create","id":"{{lockedEntry}}","busId":"{{busId}}","officerId":"{{officerId}}","tickets":42,"amountPaise":1260000,"deviceCreatedAt":"{{yesterday:O}}"}]}
            """;
        Assert.Equal(
            $$"""{"results":[{"id":"{{officerId}}","status":"accepted"},{"id":"{{busId}}","status":"accepted"},{"id":"{{entryId}}","status":"accepted"},{"id":"{{lockedEntry}}","status":"accepted"}]}""",
            await PushTextAsync(first));

        // PushTests.Same_payload_twice_returns_duplicate_for_all_and_adds_no_rows
        Assert.Equal(
            $$"""{"results":[{"id":"{{officerId}}","status":"duplicate"},{"id":"{{busId}}","status":"duplicate"},{"id":"{{entryId}}","status":"duplicate"},{"id":"{{lockedEntry}}","status":"duplicate"}]}""",
            await PushTextAsync(first));

        // PushTests.Bus_with_known_reg_in_other_format_returns_merged_with_canonicalId_and_alias (+ resend)
        var merge = $$"""{"deviceId":"device-1","officers":[],"buses":[{"id":"{{otherBus}}","regNo":"jh 01-ab {{suffix.ToLowerInvariant()}}","busType":1,"createdAt":"2026-12-03T10:00:00+00:00"}],"entries":[]}""";
        Assert.Equal($$"""{"results":[{"id":"{{otherBus}}","status":"merged","canonicalId":"{{busId}}"}]}""", await PushTextAsync(merge));
        Assert.Equal($$"""{"results":[{"id":"{{otherBus}}","status":"duplicate","canonicalId":"{{busId}}"}]}""", await PushTextAsync(merge));

        // PushTests.DAY_LOCKED_update_and_void_carry_the_current_server_entry and
        // Rejected_items_are_stored_with_the_item_as_sent_and_logged_without_names_or_amounts
        var mixed = $$"""
            {"deviceId":"device-1",
             "officers":[{"id":"{{blankOfficer}}","name":"   ","createdAt":"2026-12-03T10:00:00+00:00"}],
             "buses":[],
             "entries":[{"op":"update","id":"{{lockedEntry}}","opId":"{{NewId()}}","officerId":null,"busId":null,"tickets":40,"amountPaise":null},
                        {"op":"create","id":"{{badEntry}}","busId":"{{otherBus}}","officerId":"{{officerId}}","tickets":-3,"amountPaise":987654,"deviceCreatedAt":"2026-12-03T10:00:00+00:00"},
                        {"op":"void","id":"{{unknownEntry}}","opId":"{{NewId()}}","officerId":null,"voidReason":"gone"},
                        {"op":"void","id":"{{entryId}}","opId":"{{NewId()}}","officerId":"{{officerId}}","voidReason":"Entered twice"}]}
            """;
        var lockedJson =
            $$"""{"id":"{{lockedEntry}}","busId":"{{busId}}","officerId":"{{officerId}}","regNoSnapshot":"JH01 AB-{{suffix}}","busTypeSnapshot":2,"officerNameSnapshot":"Rakesh Kumar {{suffix}}","tickets":42,"amountPaise":1260000,"businessDate":"2026-12-02","deviceCreatedAt":"2026-12-02T10:00:00+00:00","isVoided":false,"voidReason":null,"clockSuspect":false,"serverReceivedAt":"2026-12-03T10:00:00+00:00","updatedAt":"2026-12-03T10:00:00+00:00"}""";
        Assert.Equal(
            $$"""{"results":[{"id":"{{blankOfficer}}","status":"rejected","code":"VALIDATION"},{"id":"{{lockedEntry}}","status":"rejected","code":"DAY_LOCKED","entry":{{lockedJson}}},{"id":"{{badEntry}}","status":"rejected","code":"VALIDATION"},{"id":"{{unknownEntry}}","status":"rejected","code":"NOT_FOUND"},{"id":"{{entryId}}","status":"accepted"}]}""",
            await PushTextAsync(mixed));

        // A v1 phone never sends the v2 arrays; explicit nulls behave the same as absent.
        var withNulls = $$"""{"deviceId":"device-1","officers":null,"buses":null,"entries":[{"op":"void","id":"{{entryId}}","opId":"{{NewId()}}","voidReason":"again"}],"vehicles":null,"passes":null}""";
        Assert.Equal($$"""{"results":[{"id":"{{entryId}}","status":"duplicate"}]}""", await PushTextAsync(withNulls));
    }

    [Fact]
    public async Task V1_pull_fields_unchanged()
    {
        var suffix = Suffix();
        var now = _factory.Clock.UtcNow;
        var officer = new Officer
        {
            Id = NewId(), Name = $"Compat Officer {suffix}", NameKey = Keys.NameKey($"Compat Officer {suffix}"),
            IsActive = true, CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        var bus = new Bus
        {
            Id = NewId(), RegNo = $"JH09CP{suffix}", RegKey = Keys.RegKey($"JH09CP{suffix}"),
            BusType = BusType.Interstate, IsActive = false, CreatedDeviceId = "device-1", CreatedAt = now, UpdatedAt = now,
        };
        var entry = new Entry
        {
            Id = NewId(), BusId = bus.Id, OfficerId = officer.Id, RegNoSnapshot = bus.RegNo, BusTypeSnapshot = bus.BusType,
            OfficerNameSnapshot = officer.Name, Tickets = 10, Amount = 12600.29m, BusinessDate = new DateOnly(2026, 12, 3),
            Shift = Shift.Evening, DeviceCreatedAt = now.AddMinutes(-5), ServerReceivedAt = now, DeviceId = "device-1",
            ClockSuspect = true, IsVoided = true, VoidReason = "Wrong bus", UpdatedAt = now.AddMinutes(1),
        };
        await using (var db = _postgres.CreateDbContext())
        {
            db.Officers.Add(officer);
            db.Buses.Add(bus);
            db.Entries.Add(entry);
            await db.SaveChangesAsync();
        }

        var v1Text = await PullTextAsync("/api/sync/pull");
        using var doc = JsonDocument.Parse(v1Text);
        var root = doc.RootElement;

        // Exactly the v1 members, in v1 order, with v1 values: no v2 member at all.
        Assert.Equal(["serverTime", "businessDate", "buses", "officers", "entries"], root.EnumerateObject().Select(p => p.Name));
        foreach (var v2Key in new[] { "vehicleTypes", "feeHistory", "vehicles", "passes", "shift" })
            Assert.DoesNotContain($"\"{v2Key}\"", v1Text);
        Assert.Equal("\"2026-12-03T10:00:00+00:00\"", root.GetProperty("serverTime").GetRawText());
        Assert.Equal("\"2026-12-03\"", root.GetProperty("businessDate").GetRawText());

        var busJson = root.GetProperty("buses").EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == bus.Id);
        Assert.Equal($$"""{"id":"{{bus.Id}}","regNo":"{{bus.RegNo}}","busType":2,"isActive":false}""", busJson.GetRawText());
        var officerJson = root.GetProperty("officers").EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == officer.Id);
        Assert.Equal($$"""{"id":"{{officer.Id}}","name":"{{officer.Name}}"}""", officerJson.GetRawText());

        // Entries: the v1 text exactly (no shift).
        var v1Entry = $$"""{"id":"{{entry.Id}}","busId":"{{bus.Id}}","officerId":"{{officer.Id}}","regNoSnapshot":"{{bus.RegNo}}","busTypeSnapshot":2,"officerNameSnapshot":"{{officer.Name}}","tickets":10,"amountPaise":1260029,"businessDate":"2026-12-03","deviceCreatedAt":"2026-12-03T09:55:00+00:00","isVoided":true,"voidReason":"Wrong bus","clockSuspect":true,"serverReceivedAt":"2026-12-03T10:00:00+00:00","updatedAt":"2026-12-03T10:01:00+00:00"}""";
        var entryJson = root.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == entry.Id);
        Assert.Equal(v1Entry, entryJson.GetRawText());

        // Any other value of v is still v1.
        foreach (var url in new[] { "/api/sync/pull?v=1", "/api/sync/pull?v=3", "/api/sync/pull?v=" })
        {
            using var other = JsonDocument.Parse(await PullTextAsync(url));
            Assert.Equal(["serverTime", "businessDate", "buses", "officers", "entries"], other.RootElement.EnumerateObject().Select(p => p.Name));
        }

        // v=2: the same v1 members first, then the v2 ones; the entry gains only "shift" at the end.
        using var v2 = JsonDocument.Parse(await PullTextAsync("/api/sync/pull?v=2"));
        Assert.Equal(
            ["serverTime", "businessDate", "buses", "officers", "entries", "vehicleTypes", "feeHistory", "vehicles", "passes"],
            v2.RootElement.EnumerateObject().Select(p => p.Name));
        var v2Entry = v2.RootElement.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == entry.Id);
        Assert.Equal(v1Entry[..^1] + ""","shift":"evening"}""", v2Entry.GetRawText());
    }

    [Fact]
    public async Task Pull_is_compressed_when_the_client_accepts_gzip_and_auth_answers_are_not()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull?v=2");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["gzip"], response.Content.Headers.ContentEncoding);
        await using (var gzip = new System.IO.Compression.GZipStream(await response.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress))
        {
            using var doc = await JsonDocument.ParseAsync(gzip);
            Assert.True(doc.RootElement.TryGetProperty("vehicles", out _));
        }

        var plain = new HttpRequestMessage(HttpMethod.Get, "/api/sync/pull");
        plain.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        var uncompressed = await _client.SendAsync(plain);
        Assert.Empty(uncompressed.Content.Headers.ContentEncoding);

        var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "device-1" }),
        };
        login.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        var loginResponse = await _client.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        Assert.Empty(loginResponse.Content.Headers.ContentEncoding);
    }

    // ---- helpers ----

    private static Guid NewId() => Guid.CreateVersion7();

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        var response = await _client.PostAsJsonAsync("/api/auth/login",
            new { username = TestAuth.OfficerUsername, password = TestAuth.OfficerPassword, deviceId = "device-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<Tokens>(Json))!.AccessToken;
    }

    private async Task<string> PushTextAsync(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/push")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> PullTextAsync(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
