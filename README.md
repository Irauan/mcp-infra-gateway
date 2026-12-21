# mcp-gateway

An MCP server in C#/.NET that governs how developers and AI agents reach databases and
infrastructure across dev, qa and prod. Everything runs locally with Docker Compose; all data is
fictional.

> **Status: slice 2 of 6.** Sign-in, roles per environment, read-only `query_database` in dev, qa and
> prod, and the audit trail. Query limits, logs, alerts and firewall rules are not built yet.

## Run it

Requires Docker and [Claude Code](https://code.claude.com).

```bash
docker compose up -d --build --wait
claude mcp add --transport http --client-id claude-code --callback-port 8090 mcp-gateway http://localhost:5080/mcp
claude mcp login mcp-gateway
```

| User | Password | Role | Sees |
|---|---|---|---|
| `alice` | `alice` | `developer` | `query_database` in dev and qa |
| `bob` | `bob` | `sre` | `query_database` in dev, qa and prod |
| `mallory` | `mallory` | none | nothing |

Then ask Claude Code: *"Using mcp-gateway, list the five largest orders in the dev shop database."*
Ask for the same in prod as `alice` and the call is denied. Both calls are in the audit trail:

```bash
docker compose exec postgres-audit psql -U postgres -d audit -c "SELECT at, phase, username, tool, environment, allowed, succeeded, duration_ms, parameters FROM audit_log ORDER BY id DESC LIMIT 5"
```

## Test it

Integration tests run against the same Compose stack (.NET 10 SDK required):

```bash
dotnet test
```

The tests add password-grant clients (`tests*`) to the local Keycloak; `docker compose down -v` removes them.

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
| PostgreSQL refuses writes, not a SQL filter | Filters can be bypassed; a missing `GRANT` cannot. `PUBLIC` also loses `TEMP` and the large-object functions, which let a plain `SELECT` write. Tests assert SQLSTATE `42501` | One database login per access level |
| Npgsql's SQL rewriting is off | By default it splits on `;` and runs each part. Off, PostgreSQL rejects multiple statements (`42601`) with no parser of ours | Named parameters are unavailable |
| Unknown `Origin` headers get 403 | The MCP spec requires it against DNS rebinding, and the SDK leaves it to the host | Browser clients must be allow-listed |

## Limitations

- Local traffic is plain HTTP on loopback. The MCP spec requires HTTPS for the authorization server
  anywhere else.
- Queries have no row, size or time limit yet (slice 3).
- Secret masking in the trail matches patterns such as `password = '...'`. A secret with no such hint,
  as in `INSERT INTO users (password) VALUES ('...')`, is stored as written.
- The audit database's administrator can still alter the trail. Shipping it to write-once storage
  would close that.
- Passwords in `compose.yaml` and `realm.json` are throwaway values for this demo.
