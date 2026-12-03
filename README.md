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
