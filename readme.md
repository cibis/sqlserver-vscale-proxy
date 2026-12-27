# SQL Server vertical-scaling proxy

A small TCP proxy that sits in front of SQL Server so you can **scale it up or move it to another server without taking the application down**. A REST API (or a config file) tells the proxy where to forward traffic. When you want to resize or replace the database, you ask the proxy to *pause* new connections, *drain* the ones in flight, *switch* to the new server and *resume*.

```
 applications ──► proxy :4433 ──► SQL Server A          before
                      │
                      │  POST /netproxy/pausedtransfer  (pause → drain → retarget)
                      ▼
 applications ──► proxy :4433 ──► SQL Server B (bigger) after   POST /netproxy/unpause
```

It started as a fork of [Stormancer/netproxy](https://github.com/Stormancer/netproxy) (MIT) and has since been reworked for .NET 8, with UDP support removed.

## Contents

- [Quick start](#quick-start)
- [How a graceful switch works](#how-a-graceful-switch-works)
- [API reference](#api-reference)
- [Configuration](#configuration)
- [Running it](#running-it) (console, API, Windows service, Docker, minikube)
- [Security](#security)
- [Testing](#testing)
- [Known limitations](#known-limitations)
- [Repository layout](#repository-layout)

## Quick start

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet run --project NetProxy.API                 # API on http://0.0.0.0:8080

# listen on :4433 and forward to a SQL Server on localhost:1433
curl -X POST http://localhost:8080/netproxy/start -H 'Content-Type: application/json' \
     -d '{"forwardIp":"127.0.0.1","forwardPort":1433,"localPort":4433}'

sqlcmd -S 127.0.0.1,4433 -U <user> -P <password> -C       # you are now talking to SQL Server through the proxy

# later: move everybody to the new server, waiting up to 30 s for running queries to finish
curl -X POST "http://localhost:8080/netproxy/transfer?waitTime=30000" -H 'Content-Type: application/json' \
     -d '{"forwardIp":"new-sql-host","forwardPort":1433,"localPort":4433}'

curl http://localhost:8080/netproxy/status
```

## How a graceful switch works

Point your applications at the proxy instead of at SQL Server, then:

| Step | What happens |
|---|---|
| **1. Pause** | The proxy stops accepting new connections (clients wait in the TCP backlog). |
| **2. Drain** | It waits up to `waitTime` ms until no connection has a request in flight. |
| **3a. Success** | The old listener is closed and the proxy starts again with the new destination. |
| **3b. Timeout** | *Graceful* (default): nothing is dropped, the proxy resumes against the **old** destination and the call returns `409`. *Forced* (`forceStopAfterWaitTime=true`): the remaining connections are dropped and the switch goes ahead. |
| **4. Resume** | With the `paused…` variants the new proxy starts **paused**, so you can resize the server first and then call `unpause`. |

**What counts as "in flight"?** The proxy does not parse the TDS protocol. A connection is *busy* when the client has sent data the server has not answered yet, or the server answered in the last 250 ms (a result set may still be streaming). Idle open connections (for example from a connection pool) do not block a switch; they are closed when the proxy stops.

**Optional second check.** If a connection string is available (`directConnectionString` in the request, or the `NETPROXY_DB_CONNECTION_STRING` setting), the proxy also asks SQL Server whether any user session is running a request (`sys.dm_exec_requests`, needs `VIEW SERVER STATE`). This catches work that did not come through the proxy. If that check cannot run (server down, bad login), the database is treated as **busy**, so a graceful stop fails safe, and a forced stop still works.

Recommended application settings, so a forced switch does not surface as errors: disable client-side connection pooling (or keep it short-lived) and retry on connection failure.

## API reference

Base path `/netproxy`. All state-changing calls are `POST`. Bodies and responses are JSON/plain text; validation problems return `400`, an operation that cannot run right now returns `409`, unexpected errors return `500` with a generic message (never a stack trace).

| Method and path | Purpose | Body | Query |
|---|---|---|---|
| `POST /start` | Start proxying. `409` if already running. | config | |
| `POST /pausedstart` | Start proxying but hold all connections until `unpause`. | config | |
| `POST /unpause` | Let held connections through. | | |
| `POST /stop` | Graceful stop; `409` if connections are still busy after `waitTime`. | | `waitTime` (ms, default 5000, max 600000), `forceStopAfterWaitTime` (default false) |
| `POST /reset` | Stop immediately and drop everything. | | |
| `POST /transfer` | Stop, then start with the new config. The new config is validated *before* anything is stopped. | config | `waitTime`, `forceStopAfterWaitTime` |
| `POST /pausedtransfer` | Same as `transfer`, but the new proxy starts paused. | config | `waitTime`, `forceStopAfterWaitTime` |
| `GET /status` | `{ "paused": bool, "running": bool, "proxies": [{ forwardHost, forwardPort, localIp, localPort, activeConnections, busyConnections, stopped }] }` (never includes connection strings) | | |
| `GET /health` | Liveness for probes: `{ "status": "ok" }` (path is `/health`, not under `/netproxy`) | | |

Operations are serialised: a second state-changing call that arrives while another is running gets `409 Another operation is in progress`. `unpause` never waits.

> **Breaking change:** `stop`, `unpause` and `reset` used to be `GET`. Update any scripts; Postman collections in `NetProxy.API/Postman` are already updated.

## Configuration

### Proxy definition (request body / console `config.json`)

| Field | Required | Description |
|---|---|---|
| `forwardIp` | yes | Host name or IP of the destination SQL Server (`mssql-service`, `10.0.0.5`, `db.example.com`). All resolved addresses are tried in order. |
| `forwardPort` | yes | Destination port, 1-65535. |
| `localPort` | yes | Port the proxy listens on, 1-65535. |
| `localIp` | no | Address to listen on. Empty = all interfaces, IPv4 and IPv6. |
| `protocol` | no | `tcp` (default) or `any`. Only TCP is implemented. |
| `directConnectionString` | no | Connection string for the optional "is the database idle?" check. Falls back to `NETPROXY_DB_CONNECTION_STRING`. (`dbConnectionString` is still accepted as an older name.) |

### Service settings

| Setting (appsettings.json or environment variable) | Default | Description |
|---|---|---|
| `APIPort` | `8080` | Port of the REST API. `ASPNETCORE_URLS` takes precedence. |
| `NETPROXY_DB_CONNECTION_STRING` | none | Default connection string for the idle check, so requests need not carry credentials. Put it in an environment variable or a Kubernetes secret, not in a file. |

Logging uses the standard `Logging` section of `appsettings.json` (console output; Windows Event Log when running as a service).

## Running it

**Console** reads `config.json` (one entry per proxy, each with its own listener) and runs until Ctrl+C:

```bash
dotnet run --project NetProxy.Console [path/to/config.json]
```

**API** (see Quick start above), or as a **Windows service**:

```powershell
dotnet publish NetProxy.API -c Release -r win-x64 -o publish
sc.exe create "SQL Server NetProxy" binPath= "C:\path\to\publish\NetProxy.API.exe"
```

**Docker**

```bash
docker build -t mssql-proxy .
docker run -d -p 8080:8080 -p 4433:4433 -e NETPROXY_DB_CONNECTION_STRING="<optional>" mssql-proxy
```

The image uses the ASP.NET runtime and runs as a non-root user. Publish whatever `localPort` you configure. To forward to a SQL Server on the Docker host, add `--add-host host.docker.internal:host-gateway` and use `host.docker.internal` as `forwardIp`.

**minikube**: see [NetProxy.API/Kubernetes/README.md](NetProxy.API/Kubernetes/README.md) for a complete, step-by-step setup with a SQL Server pod, the proxy, secrets and probes.

## Security

- **The API has no authentication.** Anyone who can reach it can redirect database traffic. Do not expose it to untrusted networks: bind it to localhost (`ASPNETCORE_URLS=http://127.0.0.1:8080`), put it behind a firewall, or restrict it with a Kubernetes `NetworkPolicy`/internal-only service.
- No credentials live in the repository. SQL passwords come from environment variables / Kubernetes secrets; the test SQL image does not contain any password.
- Connection strings are never logged and never returned by `/status`.
- Errors return a generic `500` body; details go to the log only.
- Request bodies are validated (host, ports, addresses, sizes) before anything is stopped or started.
- The proxy forwards bytes untouched, so TLS between the client and SQL Server still works end to end (`TrustServerCertificate`/certificates are the client's business).

## Testing

```bash
dotnet test
```

runs **90 tests that need nothing but .NET**: configuration validation, the proxy manager (start/stop/transfer/pause, graceful vs forced, drain behaviour, port conflicts, backend outages, concurrency), the TCP proxy itself (idle timeout, busy detection) and the HTTP API end to end in-process. They use a tiny fake "database" that answers after a configurable delay.

Two further suites are **opt-in** because they need real infrastructure and run workloads of several minutes:

*SQL Server load tests* (5 worker threads running `WAITFOR DELAY` queries through the proxy while it is transferred, paused, stopped):

```bash
export SA_PASSWORD='<password>' TEST_USER_PASSWORD='<password>'
docker compose -f docker-compose.sql-tests.yml up -d --build       # SQL Server on :14330

export NETPROXY_SQL_TESTS=1 TEST_USER_PASSWORD='<same>' \
       DirectConnectionString='data source=127.0.0.1,14330;initial catalog=master;user id=test_user;pwd=${TEST_USER_PASSWORD};TrustServerCertificate=True'
dotnet test --filter DirectAPITests
```

*Kubernetes tests*: the same scenarios against the minikube deployment, over HTTP. Set `NETPROXY_K8S_TESTS=1`; see the [Kubernetes README](NetProxy.API/Kubernetes/README.md#6-run-the-kubernetes-tests).

`${NAME}` placeholders in `testconfig.json` and in environment overrides are expanded from environment variables, so no password has to be written down.

## Known limitations

- The switch is **not atomic at the socket level**: the old listener is closed and the new one opened a few milliseconds later, during which a *new* connection attempt is refused (clients with retry, as recommended above, do not notice). Keeping one listener and swapping only the destination would remove this gap.
- Busy detection is a heuristic on traffic direction and timing. A long result set that pauses for more than 250 ms mid-stream looks idle; configure the database idle check for stronger guarantees.
- Connections with no traffic for 4 minutes are closed by the proxy, including idle pooled ones.
- Very long-running transactions cannot be moved without dropping them: use `forceStopAfterWaitTime` consciously.
- One destination per proxy instance; one active proxy per API process.
- Only TCP; no TLS termination.

## Repository layout

| Path | Contents |
|---|---|
| `NetProxy.Core` | The library: `ProxyManager` (orchestration), `TcpProxy` (listener, drain, connections), `ProxyConfig` |
| `NetProxy.API` | ASP.NET Core API, Dockerfile target, Kubernetes manifests, Postman collections |
| `NetProxy.Console` | Console host driven by `config.json` |
| `NetProxy.Tests` | Unit/API tests (`Unit/`) and opt-in SQL/Kubernetes suites (`Integration/`) |
| `docker-compose.sql-tests.yml` | Throw-away SQL Server for the SQL load tests |

Licensed under the MIT license (see `LICENSE.md`).
