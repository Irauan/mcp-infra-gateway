#!/bin/bash
# Append-only trail: the gateway's login may INSERT and nothing else, not even read it back.
set -euo pipefail
psql -v ON_ERROR_STOP=1 -v audit_password="$AUDIT_DB_PASSWORD" \
     --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
CREATE TABLE audit_log (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  at timestamptz NOT NULL DEFAULT clock_timestamp(),
  call_id uuid NOT NULL,
  -- 'decision' is written before the tool runs, 'outcome' after it.
  phase text NOT NULL CHECK (phase IN ('decision', 'outcome')),
  user_id text NOT NULL,
  username text NOT NULL,
  client text NOT NULL,
  tool text NOT NULL,
  environment text,
  parameters jsonb,
  allowed boolean NOT NULL,
  denied_reason text,
  succeeded boolean,
  duration_ms integer
);
REVOKE ALL ON DATABASE audit FROM PUBLIC;
CREATE ROLE audit_writer LOGIN PASSWORD :'audit_password';
GRANT CONNECT ON DATABASE audit TO audit_writer;
-- "id" and "at" are left out, so the gateway cannot choose or backdate them.
GRANT INSERT (call_id, phase, user_id, username, client, tool, environment, parameters, allowed, denied_reason, succeeded, duration_ms)
  ON audit_log TO audit_writer;
SQL
