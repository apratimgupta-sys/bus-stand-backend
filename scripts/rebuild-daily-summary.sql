-- Rebuilds daily_bus_summary from entries (non-voided entries only), the same way the API
-- recomputes one row: counts and totals per (business_date, bus_id), and bus_type from the
-- most recently received entry.
--
-- Run it with the API stopped, or at a quiet time: it runs in one transaction and holds a
-- SHARE lock on entries (writes wait) while it works.
--
--   psql "<connection string>" -v ON_ERROR_STOP=1 -f backend/scripts/rebuild-daily-summary.sql

BEGIN;

LOCK TABLE entries IN SHARE MODE;
LOCK TABLE daily_bus_summary IN EXCLUSIVE MODE;

DELETE FROM daily_bus_summary;

INSERT INTO daily_bus_summary
    (business_date, bus_id, bus_type, entry_count, tickets_total, amount_total, updated_at)
SELECT e.business_date,
       e.bus_id,
       (array_agg(e.bus_type_snapshot ORDER BY e.server_received_at DESC, e.id DESC))[1],
       count(*)::int,
       sum(e.tickets)::int,
       sum(e.amount),
       now()
FROM entries e
WHERE NOT e.is_voided
GROUP BY e.business_date, e.bus_id;

COMMIT;
