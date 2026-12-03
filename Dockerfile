# syntax=docker/dockerfile:1
# Build context: the backend/ directory.  docker build -t rmc-bus-stand-api backend

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so the layer is cached until a project file changes.
COPY src/RmcBusStand.Api/RmcBusStand.Api.csproj src/RmcBusStand.Api/
RUN dotnet restore src/RmcBusStand.Api/RmcBusStand.Api.csproj

COPY src/ src/
RUN dotnet publish src/RmcBusStand.Api/RmcBusStand.Api.csproj \
    -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./

# Non-root user. Secrets (ConnectionStrings__Default, Auth__*) are supplied at run time.
RUN groupadd --system app && useradd --system --gid app --no-create-home app
USER app

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

ENTRYPOINT ["dotnet", "RmcBusStand.Api.dll"]
