# syntax=docker/dockerfile:1
# Build context: the backend/ directory.
#   API:      docker build --target runtime  -t rmc-bus-stand-api backend
#   Migrator: docker build --target migrator -t rmc-bus-stand-migrator backend

# Image tags are pinned to SDK 10.0.404 (global.json accepts any 10.0.4xx) and the runtime it ships (10.0.15).
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src

# Restore first so the layer is cached until a project or lock file changes.
# Locked mode: the restore must match the committed packages.lock.json exactly.
COPY global.json Directory.Build.props ./
COPY src/RmcBusStand.Api/RmcBusStand.Api.csproj src/RmcBusStand.Api/packages.lock.json src/RmcBusStand.Api/
RUN dotnet restore src/RmcBusStand.Api/RmcBusStand.Api.csproj --locked-mode

COPY src/ src/
RUN dotnet publish src/RmcBusStand.Api/RmcBusStand.Api.csproj \
    -c Release --no-restore -o /app/publish /p:UseAppHost=false

# Migration bundle: one executable that applies every pending EF Core migration (and creates
# the database if it is missing). Build with --target migrator; run it before the API.
FROM build AS bundle
COPY .config/ .config/
RUN dotnet tool restore
RUN dotnet tool run dotnet-ef migrations bundle \
    --project src/RmcBusStand.Api/RmcBusStand.Api.csproj \
    --configuration Release --output /app/efbundle

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS migrator
WORKDIR /app
COPY --from=bundle /app/efbundle ./efbundle
USER $APP_UID
# Reads ConnectionStrings__Default, or pass --connection "<connection string>".
ENTRYPOINT ["./efbundle"]

# The API (the default target, so it stays last).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./

# Non-root: the base image ships an `app` user (UID in $APP_UID).
# Secrets (ConnectionStrings__Default, Auth__*) are supplied at run time.
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

ENTRYPOINT ["dotnet", "RmcBusStand.Api.dll"]
