#!/usr/bin/env bash
# Admin dashboard performance check (a script, not a unit test).
#
# Seeds a scratch database with DAYS x PER_DAY vehicle passes (default 366 x 2,000 = 732,000) ending today (IST),
# with deposits for most shifts, starts the API against it, times GET /api/admin/dashboard for several ranges and
# filters, then captures EXPLAIN ANALYZE of every query one 366-day request runs (auto_explain, read back from the
# Postgres server log).
#
#   backend/scripts/dashboard-perf.sh             seed (when the scratch database is empty), time, explain
#   RESEED=1 backend/scripts/dashboard-perf.sh    drop the scratch database and seed it again
#   KEEP=1 ...                                    keep the scratch database afterwards (default: kept; DROP=1 drops it)
#
# Needs: psql, curl, a Postgres server you may create databases on (superuser for auto_explain), the dotnet SDK
# and the local dotnet-ef tool (dotnet tool restore). Settings (env):
#   PGHOST=localhost PGPORT=5432 PGUSER=postgres PGPASSWORD=postgres  PERF_DB=dashboard_perf
#   DAYS=366 PER_DAY=2000 RUNS=5 PORT=5199
#   SEED_DAYS=$DAYS  days of history to seed (e.g. 732 so the previous period of a 366-day range is full too)
#   SINGLE_CORE=1   run the timings with max_parallel_workers_per_gather = 0 (closer to a 1-vCPU database)
#   PG_LOG=/var/log/postgresql/postgresql-16-main.log   (where the server writes its log; for the EXPLAIN step)
set -euo pipefail

backend_dir="$(cd "$(dirname "$0")/.." && pwd)"
cd "$backend_dir"

export PGHOST="${PGHOST:-localhost}" PGPORT="${PGPORT:-5432}" PGUSER="${PGUSER:-postgres}" PGPASSWORD="${PGPASSWORD:-postgres}"
db="${PERF_DB:-dashboard_perf}"
days="${DAYS:-366}"
seed_days="${SEED_DAYS:-$days}"
per_day="${PER_DAY:-2000}"
runs="${RUNS:-5}"
port="${PORT:-5199}"
pg_log="${PG_LOG:-$(ls /var/log/postgresql/postgresql-*-main.log 2>/dev/null | head -n1)}"
conn="Host=$PGHOST;Port=$PGPORT;Username=$PGUSER;Password=$PGPASSWORD;Database=$db"
admin_user="perf-admin"
admin_pw="perf-$(od -An -N8 -tx1 /dev/urandom | tr -d ' \n')"
jwt_key="perf-jwt-$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')"
today="$(TZ=Asia/Kolkata date +%F)"
from_year="$(TZ=Asia/Kolkata date -d "$today -$((days - 1)) days" +%F)"
seed_from="$(TZ=Asia/Kolkata date -d "$today -$((seed_days - 1)) days" +%F)"
api_pid=""

psql_db() { psql -v ON_ERROR_STOP=1 -qAt -d "$db" "$@"; }

cleanup() {
  if [[ -n "$api_pid" ]]; then kill "$api_pid" 2>/dev/null || true; wait "$api_pid" 2>/dev/null || true; fi
  psql -qAt -d postgres -c "ALTER DATABASE \"$db\" RESET ALL" >/dev/null 2>&1 || true
  if [[ "${DROP:-0}" == 1 ]]; then psql -qAt -d postgres -c "DROP DATABASE IF EXISTS \"$db\" WITH (FORCE)" >/dev/null; fi
}
trap cleanup EXIT

# ---- 1. scratch database ----
if [[ "${RESEED:-0}" == 1 ]]; then
  psql -qAt -d postgres -c "DROP DATABASE IF EXISTS \"$db\" WITH (FORCE)"
fi
if [[ -z "$(psql -qAt -d postgres -c "SELECT 1 FROM pg_database WHERE datname = '$db'")" ]]; then
  psql -qAt -d postgres -c "CREATE DATABASE \"$db\""
fi
echo "== build + migrate"
dotnet build src/RmcBusStand.Api -c Release -v quiet -nologo >/dev/null
dotnet tool run dotnet-ef database update --project src/RmcBusStand.Api --configuration Release --no-build \
  --connection "$conn" >/dev/null

existing="$(psql_db -c "SELECT count(*) FROM vehicle_passes")"
if [[ "$existing" == 0 ]]; then
  echo "== seed $seed_days days x $per_day passes ($seed_from .. $today)"
  start=$(date +%s)
  psql_db <<SQL
-- 8 officers, 5,000 vehicles spread over the seeded vehicle types.
INSERT INTO officers (id, name, name_key, is_active, created_device_id, created_at, updated_at)
SELECT gen_random_uuid(), 'Perf Officer ' || i, 'perfofficer' || i, true, 'perf', now(), now()
FROM generate_series(1, 8) i;

CREATE TEMP TABLE o AS SELECT row_number() OVER (ORDER BY id) AS rn, id, name FROM officers;
CREATE TEMP TABLE t AS SELECT row_number() OVER (ORDER BY sort_order) AS rn, id, name FROM vehicle_types;

INSERT INTO vehicles (id, reg_no, reg_key, vehicle_type_id, is_active, created_at, updated_at)
SELECT gen_random_uuid(), 'JH01PF' || lpad(i::text, 5, '0'), 'JH01PF' || lpad(i::text, 5, '0'),
       (SELECT id FROM t WHERE rn = 1 + i % (SELECT count(*) FROM t)), true, now(), now()
FROM generate_series(1, 5000) i;

CREATE TEMP TABLE v AS
SELECT row_number() OVER (ORDER BY v.id) AS rn, v.id, v.reg_no, v.vehicle_type_id, t.name AS type_name
FROM vehicles v JOIN t ON t.id = v.vehicle_type_id;

-- Passes: device time 05:00-22:59 IST; ~1% voided, ~2% fee differs, ~0.5% clock-suspect (server time 2 min later).
INSERT INTO vehicle_passes (id, vehicle_id, reg_no_snapshot, vehicle_type_id, vehicle_type_name_snapshot, fee, fee_differs,
    officer_id, officer_name_snapshot, business_date, shift, device_created_at, server_received_at, device_id,
    clock_suspect, is_voided, void_reason, updated_at)
SELECT gen_random_uuid(), v.id, v.reg_no, v.vehicle_type_id, v.type_name,
       (ARRAY[20, 50, 150])[1 + (x.r3 * 3)::int % 3], x.r4 < 0.02,
       o.id, o.name, x.day, CASE WHEN x.minute < 13 * 60 THEN 1 ELSE 2 END,
       x.at, x.at + CASE WHEN x.r5 < 0.005 THEN interval '2 minutes' ELSE interval '3 seconds' END, 'perf',
       x.r5 < 0.005, x.r6 < 0.01, CASE WHEN x.r6 < 0.01 THEN 'perf' END, x.at
FROM (
  SELECT y.*, ((y.day + make_interval(mins => y.minute))::timestamp AT TIME ZONE 'Asia/Kolkata') AS at
  FROM (
    SELECT d.ts::date AS day, 5 * 60 + floor(random() * 18 * 60)::int AS minute,
           1 + floor(random() * 5000)::int AS vrn, 1 + floor(random() * 8)::int AS orn,
           random() AS r3, random() AS r4, random() AS r5, random() AS r6
    FROM generate_series(date '$seed_from', date '$today', interval '1 day') AS d(ts)
    CROSS JOIN generate_series(1, $per_day) AS n(i)
  ) y
) x
JOIN v ON v.rn = x.vrn
JOIN o ON o.rn = x.orn;

-- Deposits for ~90% of shifts: expected ± up to ₹200.
INSERT INTO shift_deposits (id, business_date, shift, amount, expected_at_recording, note, recorded_by_user_id, recorded_at, updated_at)
SELECT gen_random_uuid(), business_date, shift, GREATEST(0, s.expected + round((random() * 400 - 200)::numeric, 0)), s.expected,
       NULL, gen_random_uuid(), now(), now()
FROM (SELECT business_date, shift, sum(fee) FILTER (WHERE NOT is_voided) AS expected
      FROM vehicle_passes GROUP BY business_date, shift) s
WHERE random() < 0.9;

VACUUM ANALYZE;
SQL
  echo "   seeded in $(( $(date +%s) - start )) s"
fi
psql_db -c "SELECT 'passes: ' || count(*) || ', days: ' || count(DISTINCT business_date) || ', table: ' || pg_size_pretty(pg_total_relation_size('vehicle_passes')) FROM vehicle_passes"
psql_db -c "SELECT 'indexes: ' || string_agg(indexname, ', ') FROM pg_indexes WHERE tablename = 'vehicle_passes'"

# ---- 2. API against the scratch database ----
start_api() {
  # The seeder creates the users at start-up but keeps an existing user's password: start from none.
  psql_db -c "DELETE FROM refresh_tokens WHERE user_id IN (SELECT id FROM users WHERE username LIKE 'perf-%');
              DELETE FROM users WHERE username LIKE 'perf-%';"
  ConnectionStrings__Default="$conn" Auth__JwtKey="$jwt_key" \
  Auth__AdminUsername="$admin_user" Auth__AdminPassword="$admin_pw" \
  Auth__OfficerUsername="perf-officer" Auth__OfficerPassword="perf-officer-$admin_pw" \
  Serilog__MinimumLevel__Default=Warning ASPNETCORE_ENVIRONMENT=Production \
    dotnet "src/RmcBusStand.Api/bin/Release/net10.0/RmcBusStand.Api.dll" --urls "http://127.0.0.1:$port" >/tmp/dashboard-perf-api.log 2>&1 &
  api_pid=$!
  for _ in $(seq 1 60); do
    curl -fs "http://127.0.0.1:$port/health" >/dev/null 2>&1 && break
    sleep 0.5
  done
  token="$(curl -fs -H 'Content-Type: application/json' \
    -d "{\"username\":\"$admin_user\",\"password\":\"$admin_pw\",\"deviceId\":\"perf\"}" \
    "http://127.0.0.1:$port/api/auth/login" | sed -E 's/.*"accessToken":"([^"]+)".*/\1/')"
}
stop_api() { kill "$api_pid" 2>/dev/null || true; wait "$api_pid" 2>/dev/null || true; api_pid=""; }

time_case() {
  local label="$1" query="$2" times=() out
  # one warm-up request, then RUNS timed ones
  curl -fs -o /dev/null -H "Authorization: Bearer $token" "http://127.0.0.1:$port/api/admin/dashboard?$query"
  for _ in $(seq 1 "$runs"); do
    out="$(curl -fs -o /tmp/dashboard-perf-body.json -w '%{time_total} %{size_download}' -H "Authorization: Bearer $token" \
      "http://127.0.0.1:$port/api/admin/dashboard?$query")"
    times+=("${out% *}")
  done
  local sorted median min max
  sorted="$(printf '%s\n' "${times[@]}" | sort -n)"
  median="$(echo "$sorted" | sed -n "$(( (runs + 1) / 2 ))p")"
  min="$(echo "$sorted" | head -n1)"; max="$(echo "$sorted" | tail -n1)"
  awk -v l="$label" -v md="$median" -v mn="$min" -v mx="$max" -v b="${out#* }" \
    'BEGIN { printf "%-34s median %6.0f ms   min %6.0f   max %6.0f   %s bytes\n", l, md * 1000, mn * 1000, mx * 1000, b }'
}

if [[ "${SINGLE_CORE:-0}" == 1 ]]; then
  psql -qAt -d postgres -c "ALTER DATABASE \"$db\" SET max_parallel_workers_per_gather = 0"
  echo "== timings, single core (no parallel workers), curl total, localhost, $runs runs after one warm-up"
else
  echo "== timings (curl total, localhost, $runs runs after one warm-up)"
fi
start_api
week_from="$(TZ=Asia/Kolkata date -d "$today -6 days" +%F)"
month_from="$(TZ=Asia/Kolkata date -d "$today -29 days" +%F)"
half_from="$(TZ=Asia/Kolkata date -d "$today -181 days" +%F)"
car="0197c000-0000-7000-8000-000000000003"
bike="0197c000-0000-7000-8000-000000000006"
time_case "today"                       "from=$today&to=$today"
time_case "7 days"                      "from=$week_from&to=$today"
time_case "30 days"                     "from=$month_from&to=$today"
time_case "182 days (week buckets)"     "from=$half_from&to=$today"
time_case "$days days"                  "from=$from_year&to=$today"
echo "   $days-day kpis: $(sed -E 's/.*"kpis":(\{[^}]*\}).*/\1/' /tmp/dashboard-perf-body.json)"
time_case "$days days, car+bike"        "from=$from_year&to=$today&vehicleTypeId=$car&vehicleTypeId=$bike"
time_case "$days days, morning"         "from=$from_year&to=$today&shift=morning"
stop_api
psql -qAt -d postgres -c "ALTER DATABASE \"$db\" RESET ALL"

# ---- 3. EXPLAIN ANALYZE of the queries one 366-day request runs ----
if [[ -n "$pg_log" && -r "$pg_log" ]]; then
  echo "== EXPLAIN ANALYZE (auto_explain, one $days-day request) from $pg_log"
  psql -qAt -d postgres <<SQL
ALTER DATABASE "$db" SET session_preload_libraries = 'auto_explain';
ALTER DATABASE "$db" SET auto_explain.log_min_duration = 0;
ALTER DATABASE "$db" SET auto_explain.log_analyze = on;
ALTER DATABASE "$db" SET auto_explain.log_buffers = on;
ALTER DATABASE "$db" SET auto_explain.log_timing = on;
SQL
  offset="$(stat -c %s "$pg_log")"
  start_api
  curl -fs -o /dev/null -H "Authorization: Bearer $token" "http://127.0.0.1:$port/api/admin/dashboard?from=$from_year&to=$today"
  sleep 1
  stop_api
  psql -qAt -d postgres -c "ALTER DATABASE \"$db\" RESET ALL"
  # Only the plans of the dashboard's own queries (vehicle_passes, entries, shift_deposits), not the auth lookups.
  tail -c +"$((offset + 1))" "$pg_log" | awk '
    /LOG:  duration: .* plan:/ { if (buf != "" && keep) print buf "\n"; buf = $0; keep = 0; next }
    /^[0-9]{4}-[0-9]{2}-[0-9]{2} / { if (buf != "" && keep) print buf "\n"; buf = ""; keep = 0; next }
    buf != "" { buf = buf "\n" $0; if ($0 ~ /vehicle_passes|entries|shift_deposits/) keep = 1 }
    END { if (buf != "" && keep) print buf }'
else
  echo "== EXPLAIN skipped: set PG_LOG to the Postgres server log (auto_explain writes plans there)"
fi
