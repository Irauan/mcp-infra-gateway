#!/bin/bash
# Fictional data plus the login the gateway uses. That role owns nothing and has SELECT only.
set -euo pipefail
psql -v ON_ERROR_STOP=1 -v gateway_password="$GATEWAY_DB_PASSWORD" -v db="$POSTGRES_DB" \
     --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
CREATE TABLE customers (id int PRIMARY KEY, name text NOT NULL, email text NOT NULL);
CREATE TABLE orders (
  id int PRIMARY KEY,
  customer_id int NOT NULL REFERENCES customers,
  total numeric(10,2) NOT NULL,
  created_at timestamptz NOT NULL);

INSERT INTO customers SELECT i, 'Customer ' || i, 'customer' || i || '@example.com' FROM generate_series(1, 50) i;
INSERT INTO orders SELECT i, 1 + i % 50, (i * 7) % 500 + 0.99, timestamptz '2026-01-01' + i * interval '1 hour'
FROM generate_series(1, 1000) i;

-- PUBLIC holds CONNECT and TEMP on every new database; take both back.
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
CREATE ROLE gateway LOGIN PASSWORD :'gateway_password';
GRANT CONNECT ON DATABASE :"db" TO gateway;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO gateway;
SQL
