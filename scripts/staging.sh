#!/usr/bin/env bash
# Staging helper for the API against Supabase.
#   scripts/staging.sh migrate   apply EF Core migrations to the staging database
#   scripts/staging.sh run       start the API locally on port 8080 against staging
#   scripts/staging.sh check     list applied migrations (needs psql)
# Settings come from .env.staging (see .env.staging.example).
set -euo pipefail

backend_dir="$(cd "$(dirname "$0")/.." && pwd)"
env_file="$backend_dir/.env.staging"

if [[ ! -f "$env_file" ]]; then
  echo "Missing $env_file — copy .env.staging.example and fill it in." >&2
  exit 1
fi

set -a
# shellcheck disable=SC1090
source "$env_file"
set +a

if [[ -z "${ConnectionStrings__Default:-}" ]]; then
  echo "ConnectionStrings__Default is not set in $env_file." >&2
  exit 1
fi

cd "$backend_dir"

case "${1:-}" in
  migrate)
    dotnet tool restore
    dotnet restore src/RmcBusStand.Api --locked-mode
    dotnet tool run dotnet-ef database update \
      --project src/RmcBusStand.Api \
      --connection "$ConnectionStrings__Default"
    ;;
  run)
    dotnet run --project src/RmcBusStand.Api --urls "http://0.0.0.0:8080"
    ;;
  check)
    # Convert the Npgsql string to libpq key=value form for psql.
    libpq="$(echo "$ConnectionStrings__Default" | tr ';' '\n' | awk -F= '
      tolower($1)=="host"{print "host=" $2}
      tolower($1)=="port"{print "port=" $2}
      tolower($1)=="database"{print "dbname=" $2}
      tolower($1)=="username"{print "user=" $2}
      tolower($1)=="password"{print "password=" substr($0, index($0,"=")+1)}' | tr '\n' ' ') sslmode=require"
    psql "$libpq" -c 'select migration_id from "__EFMigrationsHistory" order by 1;'
    ;;
  *)
    echo "Usage: $0 migrate|run|check" >&2
    exit 2
    ;;
esac
