# RMC Bus Stand backend

ASP.NET Core 10 API for the bus stand MIS, backed by PostgreSQL 16.

## Layout

- `RmcBusStand.sln`: solution file
- `src/RmcBusStand.Api/`: the Web API
- `tests/RmcBusStand.Api.Tests/`: xUnit integration tests
- `docker-compose.yml`: local PostgreSQL 16 with a named volume
- `scripts/`: runbook SQL (`rebuild-daily-summary.sql`)
- `docs/sync-contract.md`: the push/pull contract for the mobile app
- `global.json`, `Directory.Build.props`, `*/packages.lock.json`: pinned SDK and packages

## Build reproducibility

- The SDK is pinned in `global.json` (10.0.404, latest patch of that band).
- Every package version is exact, and each project commits a `packages.lock.json`.
  CI and the image restore with `--locked-mode`, so a restore that would change the
  lock file fails. After changing a package, run `dotnet restore` and commit the
  updated lock files.
- The images are pinned to `sdk:10.0.404` and `aspnet:10.0.15`.
- `dotnet-ef` (local tool, `.config/dotnet-tools.json`) and
  `Microsoft.EntityFrameworkCore.Design` are both 10.0.15.

## Run PostgreSQL locally

```sh
docker compose -f docker-compose.yml up -d
```

The server listens on `localhost:5432` with user `postgres` and password `postgres`.

## Run tests

Tests use the server named in `TEST_PG_CONNECTION`. Each run creates its own
database and drops it afterwards.

```sh
export TEST_PG_CONNECTION="Host=localhost;Port=5432;Username=postgres;Password=postgres"
dotnet restore RmcBusStand.sln --locked-mode
dotnet test RmcBusStand.sln --no-restore
```

If `TEST_PG_CONNECTION` is not set, the tests start a `postgres:16` container
with Testcontainers, which needs a running Docker daemon.

## Configuration

Secrets come from environment variables only; nothing secret is committed.
`appsettings.Staging.json` and `appsettings.Production.json` hold log levels
and other non-secret settings.

Environment variables:

- `ASPNETCORE_ENVIRONMENT`: `Staging` or `Production`
- `ConnectionStrings__Default`: PostgreSQL connection string
- `Auth__JwtKey`
- `Auth__OfficerUsername`, `Auth__OfficerPassword`
- `Auth__AdminUsername`, `Auth__AdminPassword`
- `ForwardedHeaders__KnownNetworks`: comma-separated CIDRs of the reverse proxy
  (for example `10.0.0.0/8`). When unset, `X-Forwarded-*` headers are ignored.
- `Cors__AllowedOrigins`: comma-separated exact origins of the web app (for example
  `https://web.example`; no `*`, no path). When unset, CORS is off.
- `Features__TicketEntries` (optional, default `false`): whether ticket money counts in a shift's
  expected cash (deposit difference, expected at recording, changed since deposit). Off: expected =
  vehicle passes only; `ticketsPaise` is still reported. Entries still sync either way. Keep it equal
  to the web build's `VITE_TICKET_ENTRIES`.
- `Entries__MinDeviceTime` (optional): device times before this are treated as a
  reset phone clock (the server's date is used and the entry is flagged
  `clock_suspect`). Default `2026-01-01T00:00:00+05:30`; set it to the go-live date.

The officer and admin usernames must differ (case-insensitive); the API refuses to
start otherwise.

## Startup order

1. **PostgreSQL** is up and reachable.
2. **Migrate** with the migration bundle (below). It applies every pending
   migration and creates the database if it does not exist. Running it again is
   harmless: "No migrations were applied".
3. **Start the API.** At startup it creates the officer and admin users if they
   are missing (it never overwrites them). On a database that has not been
   migrated it stops at once with "Database not migrated: run the migration
   bundle ...", so step 2 always comes first, including after every upgrade.

## Migrations

On a deploy host, use the migrator image; it needs no SDK and no repository:

```sh
docker build --target migrator -t rmc-bus-stand-migrator .
docker run --rm -e ConnectionStrings__Default="<connection string>" rmc-bus-stand-migrator
```

The bundle also accepts `--connection "<connection string>"`.

From a developer machine with the SDK:

```sh
dotnet tool restore
dotnet tool run dotnet-ef database update --project src/RmcBusStand.Api --connection "<connection string>"
```

New migrations: `dotnet tool run dotnet-ef migrations add <Name> --project src/RmcBusStand.Api --output-dir Data/Migrations`.

For Supabase, use the session pooler (port 5432) or the direct connection, not the transaction pooler (6543).

## Admin dashboard

`GET /api/admin/dashboard` (Admin only) returns the figures of one period for the web dashboard, and `GET /api/admin/passes/export` the same filtered passes as CSV. The wire shape and rules are in `docs/sync-contract.md`, section 7.4.

- **Range:** `from` and `to` (`YYYY-MM-DD`, IST). `to` may not be after today, the span is at most 366 days, the earliest date is 2020-01-01. The previous period has the same length and ends the day before `from`. The series buckets by day (up to 31 days), week (up to 182 days, starting Monday) or month.
- **Filters:** `vehicleTypeId` and `officerId` (repeat for several), and `shift=morning|evening`. A bad range or an unknown id is `400 VALIDATION`.
- **Voided passes** are left out of every total and counted under issues. Busy hours use the same resolved instant as the business date, in IST.
- **Deposits and filters:** deposits belong to a shift, so `depositedPaise`, `expectedPaise`, `differencePaise` and the `deposits` rows follow only the shift filter. A type or officer filter does not change them. Expected cash follows `Features__TicketEntries`, like the Daily record.
- **CSV:** `text/csv; charset=utf-8` with a BOM, `Content-Disposition: attachment; filename="passes_<from>_<to>.csv"` (exposed to the web origin through CORS), streamed row by row. Columns: Date, Time (IST), Shift, Registration, Vehicle type, Fee (₹) (2 decimals), Fee differs (Yes/No), Status (Active/Voided), Void reason, Officer, Pass ID. Voided passes are included; rows are ordered by date, then time. Text starting with `=`, `+`, `-`, `@`, a tab or a carriage return gets a leading apostrophe so a spreadsheet does not run it as a formula.

### Migration

The migration `AddDashboardIndexes` adds two partial indexes on `vehicle_passes`: one for the issue counts and the latest issues (about 3% of rows), and one for the per-shift totals (about 22 MB per year of 2,000 passes a day). Deploy it with the usual migration bundle, before the new API starts.

The migration `MakePassVehicleOptional` lets a pass have no vehicle: `vehicle_id` and `reg_no_snapshot` become nullable (both null together, enforced by a check constraint) for passes saved without a registration. Existing rows are unchanged. Apply it before the new API starts, and deploy the web app right after the API.

### Timing

Totals are computed in the database. `scripts/dashboard-perf.sh` seeds 366 days of 2,000 passes (732,000 rows) into a scratch database, starts the API and times the endpoint (`SEED_DAYS=732` seeds two years, `SINGLE_CORE=1` turns off parallel queries, `RESEED=1` starts over). Measured on a 2-vCPU machine shared with other work, so expect about 100 ms either way. Median of 5 requests, including HTTP and auth (30–60 ms):

| 366-day range, no filter | Time |
| --- | --- |
| 1 year of data | 457 ms (another run: 422) |
| 1 year of data, single core | 446 ms |
| 2 years of data (previous period full) | 648 ms |
| 2 years of data, single core | 741 ms |

Other ranges on 1 year of data: Today 17 ms, 7 days 21 ms, 30 days 64 ms, 182 days 272 ms, 366 days with car + bike filter 504 ms, morning shift only 332 ms.

The target is under 500 ms for 366 days at about 2,000 passes a day. It is met for the first year and **missed once about two years of history exist**: the busy-hours query runs on one core (the planner misjudges its group count) and costs about 240 ms by itself. Render's free plan is slower than the machine used here, and the figures were **not measured on Render**. Short ranges, which are the common case, are far inside the target. If the year view is too slow in production, the options are: take the hour counts from the device time with `CREATE STATISTICS` so the query can run in parallel, and correct the few server-time rows separately; or keep a pre-aggregated daily table.

## Staging (Supabase)

1. Copy `.env.staging.example` to `.env.staging` and fill it in. The file is git-ignored.
2. Apply the migrations: `scripts/staging.sh migrate`
3. Check what's applied (needs `psql`): `scripts/staging.sh check`
4. Run the API locally against staging: `scripts/staging.sh run` (listens on port 8080; the officer and admin logins are created on first start).

## Rebuilding the daily summary

`daily_bus_summary` is a read model kept in step with `entries` on every write. To
rebuild it from `entries` (for example after a manual data fix), run with the API
stopped:

```sh
psql "<connection string>" -v ON_ERROR_STOP=1 -f scripts/rebuild-daily-summary.sql
```

## Health

`GET /health` is anonymous and returns 200 when the database answers, 503 otherwise.

## Container

```sh
docker build --target runtime -t rmc-bus-stand-api .
docker run -p 8080:8080 -e ConnectionStrings__Default=... -e Auth__JwtKey=... \
  -e Auth__OfficerUsername=... -e Auth__OfficerPassword=... \
  -e Auth__AdminUsername=... -e Auth__AdminPassword=... rmc-bus-stand-api
```

The image runs as a non-root user and listens on port 8080. CI builds both images,
migrates a fresh database with the migrator and checks that the API answers `/health`.

## Errors and logs

Every error is an RFC 7807 problem response with a stable `code`
(`VALIDATION`, `UNAUTHORIZED`, `FORBIDDEN`, `NOT_FOUND`, `METHOD_NOT_ALLOWED`,
`CONFLICT`, `DAY_LOCKED`, `RATE_LIMITED`, `RETRY`, `INTERNAL`); see
`docs/sync-contract.md`. Every endpoint needs a signed-in user except login,
refresh and `/health`, so an anonymous request to an unknown path gets 401.
Logs are compact JSON on the console; request bodies and credentials are never logged.
Rejected push items are logged at Warning with ids and codes only, and stored in
`rejected_items` (admin: `GET /api/admin/rejected-items`).
