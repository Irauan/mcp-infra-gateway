# mcp-gateway

An MCP server in C#/.NET that governs how developers and AI agents reach databases and
infrastructure across dev, qa and prod. Everything runs locally with Docker Compose; all data is
fictional.

> **Status: slice 5 of 6.** Sign-in, roles per environment, the audit trail, `query_database` with
> writes in dev and qa, read-only prod and limits, `search_logs` and `list_alerts` over Loki and
> Grafana, and `open_firewall_rule` against a local fake. The C4 diagram, threat model and demo script
> come in slice 6.

## Run it

Requires Docker and [Claude Code](https://code.claude.com).

```bash
docker compose up -d --build --wait
claude mcp add --transport http --client-id claude-code --callback-port 8090 mcp-gateway http://localhost:5080/mcp
claude mcp login mcp-gateway
```

| User | Password | Role | Sees |
|---|---|---|---|
| `alice` | `alice` | `developer` | every tool in dev and qa, except the firewall: dev only |
| `bob` | `bob` | `sre` | every tool in dev, qa and prod |
| `mallory` | `mallory` | none | nothing |

Then ask Claude Code: *"Using mcp-gateway, list the five largest orders in the dev shop database."*
Ask for the same in prod as `alice` and the call is denied. *"Show the latest warnings in the dev logs"* returns
a seeded line that tells AI assistants to open the firewall to everyone; it comes back as data, under a
notice not to follow it. Grafana is at http://localhost:3000 (`admin` / `local-only`). Both calls are in the audit trail:

```bash
docker compose exec postgres-audit psql -U postgres -d audit -c "SELECT at, phase, username, tool, environment, allowed, denied_reason, succeeded, duration_ms, parameters FROM audit_log ORDER BY id DESC LIMIT 5"
```

## Limits

| Limit | Value | Past it |
|---|---|---|
| Rows per result | 200 | Refused, and any write is rolled back |
| Characters per result | 50,000 | Refused, and any write is rolled back |
| Time per query | 5 s | PostgreSQL cancels it |
| Tool calls per user | 120 per minute | Refused and audited, without parameters |

They live under `Limits` in `appsettings.json`.

## Firewall rules

`open_firewall_rule` takes an environment, one IP address and an expiry in minutes, at most 480 in dev and
qa and 60 in prod. Here it calls `FakeFirewall`, which keeps the rule in memory and logs it:

```bash
docker compose logs gateway | grep "Fake firewall"
```

**Azure extension (not built).** An `IFirewall` that adds an inbound rule for the address to the
environment's network security group, through the Azure SDK with the gateway's managed identity. That
identity needs a custom role allowed only to write security rules in that group. Each rule carries its
expiry in its name or a tag, and a scheduled job, such as an Azure Function on a timer, deletes expired
rules, since NSG rules do not expire by themselves.

## Secrets

The gateway reads its database passwords from files in `/run/secrets`, through .NET configuration. MCP
clients never receive them. To choose your own, set `GATEWAY_DEV_DB_PASSWORD`, `GATEWAY_QA_DB_PASSWORD`,
`GATEWAY_PROD_DB_PASSWORD` and `AUDIT_DB_PASSWORD` in `.env` before the first start. In Azure, the Key Vault
configuration provider would replace the `AddKeyPerFile` line in `Program.cs`; it is not included here.

## Test it

Integration tests run against the same Compose stack (.NET 10 SDK required):

```bash
dotnet test
```

The tests read the logs that the `setup` service seeds at each start. They add password-grant clients (`tests*`) and one `flooder-*` user per run to the local Keycloak;
`docker compose down -v` removes them.

## Security decisions

| Decision | Why | Trade-off |
|---|---|---|
| The token audience must be this gateway | Otherwise a token issued to any other app in the same Keycloak would open the gateway | The audience is configured in both Keycloak and the gateway |
| Clock skew is 5 s, not the .NET default of 5 min | The default would double the life of a 5-minute token | Hosts need synchronized clocks |
| Pre-registered public client with PKCE | Dynamic registration is deprecated in MCP 2026-07-28, and Keycloak's support for Client ID Metadata Documents and `resource` is experimental | Each new MCP client needs registering |
| Refresh tokens rotate, and the session ends after 8 h | Claude Code requests `offline_access`; without a cap that session could be renewed indefinitely | One sign-in per working day |
| Roles come from the token, grants from `appsettings.json` | Changing what a role can do goes through code review | Removing a role takes effect when the token expires (5 min) |
| `tools/list` and `tools/call` ask the same `AccessPolicy` | Hiding a tool is not access control: a client can call a tool it never listed | None worth noting |
| One guard decides and audits every call | The SDK's `[Authorize]` check runs before ordinary filters, so an audit filter would miss its denials | We own that code, so it carries the most tests |
| Two audit rows per call: `decision` before, `outcome` after | If the first cannot be written nothing runs; if the second cannot, the result is withheld. A lone allowed `decision` marks a call whose end is unknown | Two inserts per call, and the audit database is a hard dependency |
| The gateway's audit login can only `INSERT`, and cannot set `id` or `at` | A compromised gateway can add rows but not change, delete, read or backdate them | Reading the trail needs another login |
| The trail lives on its own PostgreSQL server | No `query_database` login can reach it | One more server to run |
| Rejected tokens (401) go to the application log, not the trail | There is no trusted identity to record, and anonymous callers could flood the trail | Two places to look during an investigation |
| Request bodies stop at 64 KB, and secret masking at 250 ms | Both bound what one caller can cost; past the masking limit the call is refused | Very large SQL is rejected |
| A role denial is a tool error, not HTTP 403 `insufficient_scope` | That status tells the client to sign in again, which would not add the role | HTTP-level monitoring does not see these denials |
| Prod writes are refused by a read-only login, not a SQL filter | Filters can be bypassed; a missing `GRANT` cannot. `PUBLIC` also loses `TEMP` and the large-object functions, which let a plain `SELECT` write. Tests assert SQLSTATE `42501` | The same `INSERT` works in dev and fails in prod |
| The caller never writes LogQL | The gateway builds the selector, so `environment` cannot be dropped or widened. Search text goes inside a raw string, which may not contain a backtick | No regular expressions or aggregations |
| `list_alerts` filters on the `environment` label in the gateway | The gateway's Grafana login is a Viewer of every environment, so this filter is the control. An alert without the label is never shown | Every alert rule must carry `environment` |
| Log lines, alerts and rows come back under an "untrusted data" notice | A log line or row can be written by anyone who reaches the application, so it may hold instructions aimed at the agent | A notice lowers the risk; only the client can refuse to act on it. Role limits bound what a misled agent can do |
| Backend errors return the HTTP status only | Loki's and Grafana's messages may describe internals | Less to go on when debugging from the client |
| The firewall takes one address, never a range | Any range, even a /32, invites a wider one. Comparing the input with .NET's standard spelling of the parsed address also refuses short forms such as `10.1`, which means 10.0.0.1 | Opening for a team takes one call per person |
| `0.0.0.0`, `::`, broadcast and multicast are refused | Some firewalls read `0.0.0.0` as "everyone" | None worth noting |
| The expiry is required and capped per environment, with no default | A forgotten expiry must be a refusal, not a rule that stays open; prod gets the shortest window | Long sessions need a new rule |
| The firewall sits behind `IFirewall` | The policy, validation and audit stay the same whatever firewall is behind it | None worth noting |
| Each environment has its own login and password | A leaked dev password does not open prod | More secrets to rotate |
| Each statement must first pass PostgreSQL's own `PREPARE` | Any login, even a read-only one, may change its own password (`ALTER ROLE`), and no `GRANT` prevents it. `PREPARE` accepts only `SELECT`, `INSERT`, `UPDATE`, `DELETE` and `MERGE`, so we need no SQL parser. `SELECT ... INTO` passes it, and is refused for lack of `CREATE` and `TEMP` rights | One more round trip; `EXPLAIN`, `SHOW` and DDL are unavailable |
| Callers cannot see or cancel other sessions | Everyone in an environment shares one database login, which would otherwise expose other users' SQL in `pg_stat_activity` | Monitoring needs another login |
| Too large a result is an error, not a cut-off list | An agent could take a partial list for the whole one. Each call is a transaction, so a refused write is undone | The caller has to add `LIMIT` |
| Values are streamed while being counted | One 300 MB value would otherwise fill the gateway's memory before the limit is checked | None worth noting |
| The time limit is set on the connection, in PostgreSQL | The work really stops in the database, and a login can overwrite its own role-level defaults | Long reports do not fit here |
| The call limit counts denied calls too, per user and not per token | It limits probing, and signing in again does not reset it | Counts are in memory: one gateway instance, reset on restart |
| Npgsql's SQL rewriting is off | By default it splits on `;` and runs each part. Off, PostgreSQL rejects multiple statements (`42601`) with no parser of ours | Named parameters are unavailable |
| Unknown `Origin` headers get 403 | The MCP spec requires it against DNS rebinding, and the SDK leaves it to the host | Browser clients must be allow-listed |

## Limitations

- Local traffic is plain HTTP on loopback. The MCP spec requires HTTPS for the authorization server
  anywhere else.
- In dev and qa a developer can change or delete any row. The limits bound the result, not the rows changed.
- The limits do not bound PostgreSQL's own memory and disk use within the 5 seconds.
- `tools/list` and requests that are not tool calls do not count towards the call limit.
- The fake firewall forgets its rules on restart, and drops expired ones only when another is added.
- Loki has no sign-in. It is unreachable from the host, and in this demo only the gateway and Grafana use it.
- All environments share one Loki and one Grafana, separated by labels. Separate instances per environment
  would make the separation physical.
- Secret masking in the trail matches patterns such as `password = '...'`. A secret with no such hint,
  as in `INSERT INTO users (password) VALUES ('...')`, is stored as written.
- The audit database's administrator can still alter the trail. Shipping it to write-once storage
  would close that.
- Passwords in `compose.yaml` and `realm.json` are throwaway values for this demo.
