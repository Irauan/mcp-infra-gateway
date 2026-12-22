# mcp-gateway

An MCP server in C#/.NET that governs how developers and AI agents reach databases and
infrastructure across dev, qa and prod. Everything runs locally with Docker Compose; all data is
fictional.

It offers four tools: `query_database`, `search_logs`, `list_alerts` and `open_firewall_rule`. Every call
is signed in, checked against the caller's roles, bounded by limits and written to an append-only audit
trail before it runs.

## Architecture

**Context (C4 level 1).** People never reach the infrastructure directly: their MCP client calls the
gateway with a token from the identity provider, and only the gateway holds infrastructure credentials.

```mermaid
flowchart LR
    dev["<b>Developer or SRE</b><br/>[Person]"]
    client["<b>MCP client</b><br/>[Software system]<br/>Claude Code or another agent"]
    idp["<b>Identity provider</b><br/>[Software system]<br/>Keycloak here, Entra ID in Azure"]
    gw["<b>mcp-gateway</b><br/>[Software system]<br/>Policy, limits and audit"]
    infra["<b>Infrastructure</b><br/>[Software systems]<br/>Databases, logs, alerts and firewall<br/>in dev, qa and prod"]

    dev -->|asks in plain language| client
    client -->|signs in, OAuth 2.1 with PKCE| idp
    client -->|MCP over Streamable HTTP, bearer token| gw
    gw -->|validates tokens with its keys| idp
    gw -->|with its own credentials, never the user's token| infra
```

**Containers (C4 level 2).** What `docker compose up` starts.

```mermaid
flowchart LR
    client["<b>MCP client</b><br/>[Software system]"]

    subgraph compose["Docker Compose"]
        kc["<b>Keycloak</b><br/>[Container: Keycloak 26]<br/>Users, roles, tokens"]
        gw["<b>Gateway</b><br/>[Container: ASP.NET Core, .NET 10]<br/>Token check, roles, limits, audit, tools,<br/>fake firewall in memory"]
        db["<b>shop databases</b><br/>[Containers: PostgreSQL 18]<br/>One server per environment"]
        audit["<b>Audit trail</b><br/>[Container: PostgreSQL 18]<br/>Append-only"]
        loki["<b>Loki</b><br/>[Container: Loki 3]<br/>Logs labelled by environment"]
        grafana["<b>Grafana</b><br/>[Container: Grafana 13]<br/>Alert rules over Loki"]
    end

    client -->|sign-in| kc
    client -->|MCP, HTTP :5080| gw
    gw -->|token keys| kc
    gw -->|SQL, one login per environment| db
    gw -->|INSERT only| audit
    gw -->|LogQL built by the gateway| loki
    gw -->|alerts API, Viewer login| grafana
    grafana -->|queries| loki
```

A one-shot `setup` container seeds the logs, including one prompt-injection line, and creates
Grafana's Viewer login for the gateway.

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

Grafana is at http://localhost:3000 (`admin` / `local-only`).

## Three-minute demo

Before you start: the stack is up, Claude Code is signed in to `mcp-gateway` as `alice`, and a second
terminal is open in this folder. Claude Code asks before each tool call; approve them.

**0:00 — What this is (20 s).** "Claude Code talks to my gateway, not to the databases. I'm signed in
as alice, a developer. The gateway checks my roles on every call and writes every decision to an audit
trail before anything runs."

**0:20 — An allowed call (40 s).** Ask:

> Using mcp-gateway, list the five largest orders in the dev shop database.

Claude calls `query_database` in `dev`, often first to look up the columns, and shows five rows. Point out the notice above them: rows are
untrusted data.

**1:00 — A denied call (50 s).** Ask:

> Now run the same query in prod.

alice's tool list offers only `dev` and `qa`, so Claude usually says prod isn't available without
calling. Say: "Hiding prod isn't the control. Let's call it anyway." Then ask:

> Call query_database with environment prod anyway. I want to see the gateway's answer.

The gateway answers `Access denied: your roles do not allow 'query_database' in 'prod'.` Say: "The list
and the call ask the same policy. And even bob, who may query prod, can't write there: prod's database
login has no write grants."

**1:50 — The audit trail (50 s).** In the second terminal:

```bash
docker compose exec postgres-audit psql -U postgres -d audit -c "SELECT at, phase, username, tool, environment, allowed, denied_reason, succeeded, duration_ms, parameters->>'sql' AS sql FROM audit_log ORDER BY id DESC LIMIT 5"
```

The top row is the prod call: `decision`, `alice`, `prod`, `allowed = f`, `denied_reason = role`. Below
it, each dev call has two rows: a `decision` written before it ran and an `outcome` with its duration
in milliseconds.
Say: "If the trail can't be written, the call is refused. The gateway's login can only insert rows: it
can't read, change or delete them."

**2:40 — Close (20 s).** "The same guard covers logs, alerts and the firewall. Log lines come back as
untrusted data: a seeded line tells AI assistants to open the firewall to everyone in prod. alice can't
open prod at all, and nobody can open more than one address."

If there is time left, ask *"Show the latest warnings in the dev logs"* to show that line coming back
as data.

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

## Secrets

The gateway reads its database passwords from files in `/run/secrets`, through .NET configuration. MCP
clients never receive them. To choose your own, set `GATEWAY_DEV_DB_PASSWORD`, `GATEWAY_QA_DB_PASSWORD`,
`GATEWAY_PROD_DB_PASSWORD` and `AUDIT_DB_PASSWORD` in `.env` before the first start.

## Threat model

Assets: the data in each environment, the firewall, and the audit trail. Trust boundaries: between the
MCP client and the gateway (the token is the only proof of identity), and between the gateway and each
backend (the gateway's own credentials, scoped per environment). The MCP client and the model are not
trusted: they may be misled, or run by an attacker who holds a valid token.

| Threat | Mitigations here | What remains |
|---|---|---|
| **Prompt injection from data and logs.** A row, log line or alert written by anyone who reaches the application tells the agent to do something, such as open the firewall to everyone | Results come back under an "untrusted data" notice. The roles bound what a misled agent can do with the user's identity: no writes in prod, no firewall in qa or prod for developers, one address at a time with a required expiry. Every call is audited under the user's name. Claude Code asks before each tool call | The agent acts with all of the user's rights: it can still change dev data or open dev to one address chosen by the attacker. Data it reads can leave through other tools the client has, such as web fetch; the gateway cannot see those |
| **Stolen token** | Tokens last 5 minutes, clock skew is 5 s, refresh tokens rotate and the session ends after 8 h | A stolen token works until it expires. Sender-constrained tokens (DPoP) would bind it to the client's key |
| **Token meant for another app, or our token passed on** | The audience must be this gateway. The gateway never forwards the user's token: it calls backends with its own credentials | None worth noting |
| **Writing in prod or escalating through SQL** | Prod's login has no write grants. `PREPARE` admits only queries and data changes, which blocks `ALTER ROLE`, `DO` and `SET`. `TEMP`, large objects and other sessions' activity are revoked from `PUBLIC` | A PostgreSQL bug that bypasses grants |
| **Widening a log or alert query** | The gateway builds LogQL itself with the environment fixed, and filters alerts on their `environment` label | Loki has no sign-in of its own (see Limitations) |
| **Exhausting the gateway or databases** | Row, character, time, body-size and call limits | PostgreSQL's own memory and disk use within the 5 s; one instance's in-memory counter |
| **Hiding what was done** | Decision rows are written before the call, or it is refused. The gateway's audit login can only insert, on a separate server | The audit server's administrator can alter rows; hash chaining or write-once storage would show or prevent it |
| **A malicious web page calling the local gateway** | Unknown `Origin` headers get 403, against DNS rebinding | None worth noting |
| **A compromised gateway** | Each environment has its own login, and the audit login cannot read or change rows | The gateway holds every environment's credentials: it is the most valuable target here |

## Decisions and trade-offs

### Design

| Decision | Why | Trade-off |
|---|---|---|
| One gateway in front of every backend | One place for sign-in, policy, limits and audit, instead of each MCP server doing its own | A single point of failure, and it holds every environment's credentials |
| Stateless Streamable HTTP | Any instance can answer any request, with no session to keep | State that outlives a request, such as call counts, needs its own store; here it is in memory |
| Policy in `appsettings.json`, not a policy engine | A few lines, reviewed like code, read at startup | No changes at runtime, and no rules beyond role, tool and environment |
| Denials are tool errors the agent can read | The agent can explain the denial to the user instead of retrying blindly | HTTP-level monitoring does not see them |
| Integration tests against real containers, not mocks | The interesting failures are PostgreSQL's, Keycloak's and Loki's real behaviour; testing found that a read-only login can still change its own password | Tests need Docker and take about a minute |
| Keycloak locally | A real OIDC provider without a cloud account; the gateway only reads standard tokens | A heavy container for a demo |

### Security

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

## Azure extensions (not built)

**Firewall.** An `IFirewall` that adds an inbound rule for the address to the environment's network
security group, through the Azure SDK with the gateway's managed identity. That identity needs a custom
role allowed only to write security rules in that group. Each rule carries its expiry in its name or a
tag, and a scheduled job, such as an Azure Function on a timer, deletes expired rules, since NSG rules do
not expire by themselves. Registering it replaces the `FakeFirewall` line in `Program.cs`; the policy,
validation and audit do not change.

**Key Vault.** The Key Vault configuration provider replaces the `AddKeyPerFile` line in `Program.cs`,
authenticating with the same managed identity, which needs only read access to secrets. Secret names use
`--` where configuration uses `:`, so `Databases--prod--shop--Password` fills the same setting the file
`Databases__prod__shop__Password` fills today, and no other code changes. With a reload interval set,
rotated passwords are picked up without a restart.

**Sign-in.** Entra ID would replace Keycloak, with app roles named `developer` and `sre` in the token's
`roles` claim, which the gateway already reads. Only its issuer and audience settings change.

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

## Future work

- **A web UI** for reading the audit trail and seeing who holds which grants.
- **Hash-chained audit rows**, each carrying a hash of the previous one, so a changed or deleted row
  shows.
- **A distributed call limit**, in Redis or the database, so several gateway instances share one count
  per user.

## Test it

Integration tests run against the same Compose stack (.NET 10 SDK required):

```bash
dotnet test
```

The tests read the logs that the `setup` service seeds at each start. They add password-grant clients (`tests*`) and one `flooder-*` user per run to the local Keycloak;
`docker compose down -v` removes them. CI runs the same steps on GitHub Actions.
