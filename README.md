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
