#!/bin/bash
# Fictional data plus this environment's own gateway login. It owns nothing, and reads only unless
# GATEWAY_CAN_WRITE is "true".
set -euo pipefail
psql -v ON_ERROR_STOP=1 -v gateway_password="$GATEWAY_DB_PASSWORD" -v db="$POSTGRES_DB" -v env="$ENVIRONMENT_NAME" \
     -v login="gateway_$ENVIRONMENT_NAME" -v can_write="${GATEWAY_CAN_WRITE:-false}" \
     --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
CREATE TABLE customers (id int PRIMARY KEY, name text NOT NULL, email text NOT NULL);
CREATE TABLE orders (
  id int PRIMARY KEY,
  customer_id int NOT NULL REFERENCES customers,
  total numeric(10,2) NOT NULL,
  created_at timestamptz NOT NULL);

INSERT INTO customers SELECT i, :'env' || ' customer ' || i, 'customer' || i || '@example.com' FROM generate_series(1, 50) i;
INSERT INTO orders SELECT i, 1 + i % 50, (i * 7) % 500 + 0.99, timestamptz '2026-01-01' + i * interval '1 hour'
FROM generate_series(1, 1000) i;

-- PUBLIC holds CONNECT and TEMP on every new database; take both back.
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
-- PUBLIC may also create large objects, so a plain SELECT lo_from_bytea(...) would write.
-- Every caller shares one login here, so without the last four, one caller could read or kill another's query.
SELECT format('REVOKE EXECUTE ON FUNCTION %s FROM PUBLIC', oid::regprocedure)
FROM pg_proc
WHERE pronamespace = 'pg_catalog'::regnamespace AND (proname LIKE 'lo\_%' OR proname IN ('loread', 'lowrite',
  'pg_stat_get_activity', 'pg_stat_get_backend_activity', 'pg_cancel_backend', 'pg_terminate_backend'))
\gexec
CREATE ROLE :"login" LOGIN PASSWORD :'gateway_password';
GRANT CONNECT ON DATABASE :"db" TO :"login";
GRANT SELECT ON ALL TABLES IN SCHEMA public TO :"login";
\if :can_write
GRANT INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO :"login";
\endif
SQL
