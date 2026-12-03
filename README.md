# RMC Bus Stand backend

ASP.NET Core 10 API for the bus stand MIS, backed by PostgreSQL 16.

## Layout

- `RmcBusStand.sln`: solution file
- `src/RmcBusStand.Api/`: the Web API
- `tests/RmcBusStand.Api.Tests/`: xUnit integration tests
- `docker-compose.yml`: local PostgreSQL 16 with a named volume

## Run PostgreSQL locally

```sh
docker compose -f backend/docker-compose.yml up -d
```

The server listens on `localhost:5432` with user `postgres` and password `postgres`.

## Run tests

Tests use the server named in `TEST_PG_CONNECTION`. Each run creates its own
database and drops it afterwards.

```sh
export TEST_PG_CONNECTION="Host=localhost;Port=5432;Username=postgres;Password=postgres"
dotnet test backend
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

## Migrations

```sh
export ConnectionStrings__Default="<connection string>"
dotnet tool restore --tool-manifest backend/.config/dotnet-tools.json
dotnet tool run dotnet-ef database update --project backend/src/RmcBusStand.Api --connection "$ConnectionStrings__Default"
```

For Supabase, use the session pooler (port 5432) or the direct connection, not the transaction pooler (6543).

## Health

`GET /health` is anonymous and returns 200 when the database answers, 503 otherwise.

## Container

```sh
docker build -t rmc-bus-stand-api backend
docker run -p 8080:8080 -e ConnectionStrings__Default=... -e Auth__JwtKey=... rmc-bus-stand-api
```

The image runs as a non-root user and listens on port 8080.

## Errors and logs

Every error is an RFC 7807 problem response with a stable `code`
(`VALIDATION`, `UNAUTHORIZED`, `FORBIDDEN`, `NOT_FOUND`, `INTERNAL`, ...).
Logs are compact JSON on the console; request bodies and credentials are never logged.
