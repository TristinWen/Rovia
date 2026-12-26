# Rovia

[Windows R15 guide · 中文](docs/R15.md) · [Route lab](docs/ROUTE-LAB.md) · [Task observations](docs/TASK-OBSERVATIONS.md) · [Release checks](docs/RELEASE.md)

Start with **Doctor** to inspect local proxy settings. Open **Task center** to plan a session,
review TCP evidence or enable local route memory. Run `rovia check --workspace . --json` to
inspect a project without launching a program or probing its services.

Rovia is a Windows proxy router for AI and developer workflows. A coding
assistant can depend on a model stream, a code host and a package index at
the same time. [Task readiness](docs/TASK-READINESS.md) checks the full set
on one route before starting a program. Compare timing thresholds offline
using local receipts. Transport is provided by sing-box or Xray.

Use the shared Windows host for proxy-aware applications, or start one
developer tool with its own loopback proxy. The [AI CLI guide](docs/AI-CLI.md)
covers task sessions, stable routing, Windows firewall recovery and timing
checks. See [ROADMAP.md](ROADMAP.md) for architecture constraints, platform
limits, setup and handoff requirements.

## Architecture

```text
Share link parser
        |
        v
    ProxyNode
        |
        v
   Rovia Core
        |
        v
Backend adapter
        |
        v
 sing-box / Xray
```

The libraries separate route selection from transport and platform operations.

- `Rovia.Core` contains reusable domain and routing logic and has no project dependencies.
- `Rovia.Config` parses external configuration into Core models.
- `Rovia.Backends` adapts Core abstractions to external proxy backends.
- `Rovia.Runtime` coordinates monitoring, diagnostics and task sessions.
- `Rovia.Platform.Windows` owns Windows proxy, firewall and process controls.
- `Rovia.Cli` hosts the runtime and exposes text, JSON and read-only MCP commands.

## Features

- Backend-independent domain models and a reusable high-level routing engine.
- VLESS parsing for TLS, Reality, flow, WebSocket, HTTP, HTTPUpgrade, and gRPC parameters.
- Trojan, VMess, SIP002 Shadowsocks, Hysteria2 and TUIC v5 parsing and sing-box mapping.
- [Ordered routing profiles and QUIC options](docs/QUIC-ROUTING.md) for Desktop and agent workflows.
- Plain-text and Base64 subscription import with stable deduplication.
- Durable local JSON storage with unknown share-link parameters preserved.
- Concurrent TCP health probes (default limit of eight) with rolling success, failure, latency, and jitter metrics.
- Deterministic stability-first scoring, hysteresis, and emergency failover.
- Startup transport fallback with real proxy-egress verification before activation.
- Deterministic sing-box configuration and managed process lifecycle.
- A CLI for importing, inspecting, probing, ranking, and connecting nodes.
- A controllable runtime host with automatic monitoring and route history.
- Windows system proxy snapshots with restoration when Rovia still owns the settings.
- Optional transparent TUN capture for applications that ignore system proxies.
- A bilingual Avalonia client with searchable routes, per-node TCP latency and live session metrics.
- Stable automatic sessions that defer score-only switches, with egress checks on replacements.
- Foreground task routing with a separate listener, route choice and stop command per task.
- Named application routes and a separate opt-in persistent Windows firewall rule.
- Configurable service timing, stream sampling and traffic path checks.
- Automatic Xray selection for VLESS XHTTP, including bounded XMUX reuse profiles for long streams.
- Memory-only live backend traffic logs, selected-connection deletion, and explicit
  display of the active proxy core in Desktop.
- Desktop/runtime protocol validation that prevents stale packaged CLI binaries
  from starting an incompatible connection.

## Build and test

Rovia requires the .NET 8 SDK. Connections use sing-box or Xray depending on
the transport. Rovia can provision the required backend on Windows.

```text
dotnet build Rovia.sln --configuration Release
dotnet test Rovia.sln --configuration Release
```

## CLI

```text
rovia capabilities --json
rovia import --stdin --json
rovia list
rovia remove <node-id>
rovia subscription-add --stdin --json
rovia subscription-list
rovia subscription-refresh [subscription-id]
rovia subscription-remove <subscription-id>
rovia probe
rovia rank
rovia check-config <node-id>
rovia connect <node-id>
rovia connect-auto [--stable]
rovia status
rovia speed-test
rovia diagnose
rovia network-diagnose [host] [port]
rovia history
rovia export-diagnostics [output.zip]
rovia disconnect --wait --json
```

`import` accepts VLESS, Trojan, VMess, Shadowsocks, HY2 and TUIC v5 links. Pipe one line
from a trusted local source for the two `--stdin` commands above. The JSON
subscription command requires HTTPS. Use the masked Desktop dialog for
interactive entry. Command arguments can appear in process lists and shell
history. `check-config` and `xhttp-profiles` withhold sensitive output by
default. Use `--reveal` only in a private interactive terminal.

### Developer tools and automation

Use **Task readiness** in Desktop to set public health targets and save
a workload. Inspect or preview it offline before any request.

```text
rovia workloads --json
rovia workloads show coding --json
rovia preflight --profile auto --workload coding --dry-run --json
```


Preview one task, then run it with the child's streams and exit code intact.
Replace the sample client with an installed executable. Inspect or stop a
running task from a second terminal.

```text
rovia run --profile auto --dry-run --json -- ai-client chat
rovia run --profile auto -- ai-client chat
rovia sessions --json
rovia status --session <task-id> --json
rovia disconnect --session <task-id> --wait --json
```

The [task launcher](docs/TASK-SESSIONS.md) sets proxy variables only for
the child and its descendants. Clients can ignore them or open direct
sockets. A running task stays on its chosen route. The shared host has
separate controls. Use `rovia mcp --stdio` for the four read-only queries
documented in the [JSON and MCP reference](docs/AGENT-API.md).

### Shared connections

`connect` starts a detached runtime host that manages the proxy core and
exposes a local proxy at `127.0.0.1:2080` by default. It verifies HTTP egress
before changing the Windows system proxy. The runtime remains active after
the invoking CLI or Desktop window exits. Use `disconnect --wait --json`
for an orderly shutdown.
Rovia restores its saved settings when the active configuration still
matches the one it applied. It leaves subsequent external changes intact.
Set `ROVIA_SING_BOX` to a custom executable path, `ROVIA_LISTEN_PORT` to change
the endpoint, or `ROVIA_DATA_DIR` to relocate local state.

Use `rovia connect-auto --stable --dry-run --json` to preview the shared
connection. Remove `--dry-run` to start it. Stable mode keeps a usable route
when another node scores higher. A failure can still cause a switch that
interrupts existing streams. Rovia tests the replacement and attempts to
restore the previous route if the new one fails verification.

Before connecting, `network-diagnose` checks the selected endpoint's DNS,
each resolved address, TCP connectivity on the target port, normal TLS
certificate validation and the configured WebSocket upgrade when applicable.
In Desktop, select a node and press **Diagnose** while disconnected to run
the same preflight.

Set `ROVIA_MODE=tun` before connecting to enable transparent TUN capture. TUN
normally requires an elevated Windows process and does not modify the Windows
HTTP proxy. The default `system-proxy` mode requires application support.
When Cloudflare WARP is active, Rovia requires `system-proxy` mode to avoid two
competing TUN interfaces.

For TLS WebSocket nodes, startup first tries the configured hostname and then its
currently resolved IPv4/IPv6 edge addresses. The original TLS server name and
WebSocket `Host` are preserved. Fallback addresses are resolved on demand.

If a server exposes multiple standard transports, import each valid share link and
add the same `rovia-fallback-group` query value to them. A manual connection tries
the selected node first, then only the explicitly grouped alternatives. For example,
the WebSocket and gRPC links for one service can both include
`rovia-fallback-group=office`. Rovia accepts a candidate only after real proxied HTTP
egress succeeds. It never guesses unsupported server transports.

Standard sing-box HTTP transport is fully mapped, including `host`, `path`,
`method`, `idleTimeout`, and `pingTimeout` share-link parameters. With TLS enabled,
it uses the normal HTTP transport over TLS supported by sing-box. Client and server
settings must match. Adding `type=http` to a WebSocket-only link cannot
create a corresponding HTTP endpoint on the server.

### Routing and DNS policy

Optional routing and DNS policy lives in `%LOCALAPPDATA%\Rovia\routing.json` (or
under `ROVIA_DATA_DIR`). Rules are evaluated in order and deterministically mapped
to sing-box `route`, `direct`, or `reject` actions. This example sends one
internal domain suffix directly and blocks a tracker.

```json
{
  "Rules": [
    { "DomainSuffixes": ["internal.example"], "Action": "Direct" },
    { "Domains": ["tracker.example"], "Action": "Block" }
  ],
  "Dns": {
    "RemoteResolver": "https://1.1.1.1/dns-query",
    "LocalResolver": "local",
    "ProxyRemoteQueries": true,
    "PreferIpv6": false,
    "EnableCache": true
  }
}
```

The sing-box adapter uses the proxy for remote DNS by default and rejects
rules without matchers. `rovia apps set client.exe proxy --dry-run --json`
previews an application rule. Remove `--dry-run` to save it to
`applications.json` for the next connection. Rules in `routing.json` take
precedence. Xray rejects TUN, a present `routing.json` or saved application
rules because it cannot apply those policies.

The separate Windows guard is a persistent firewall rule for an absolute
executable path across Windows users. **Disconnecting does not remove it.**
Review [guard scope, confirmation and recovery](docs/AI-CLI.md#application-rules-and-windows-guard)
before enabling the rule.

### Diagnostics

[Service timing](docs/SERVICE-DIAGNOSTICS.md) measures configured HTTPS
health endpoints and short stream samples. [Privacy checks](docs/PRIVACY-CHECKS.md)
inspect configuration locally with `rovia privacy --json`. Add `--test`
only after reviewing the configured responders and system-path permissions.

`speed-test` warms the proxy connection, reports the median of three
application latency samples and downloads a sample of up to 512 KiB.
Periodic monitoring does not run this throughput test.

`history` shows the newest bounded health samples and route changes, including
whether a switch was caused by failure or by a score improvement large enough to
cross the configured hysteresis threshold. The same latest switch reason appears
in Desktop runtime status. The JSON history omits free-text reasons.

### Backend provisioning

VLESS XHTTP nodes use a verified official Xray binary because sing-box does not
support that transport. Run `rovia xhttp-profiles <node-id>` to inspect
available profiles. See [docs/XHTTP-STABILITY.md](docs/XHTTP-STABILITY.md)
for parameter boundaries, validation, rollback, and the Worker-side work that must
remain in the EdgeTunnel repository.

Rovia manages its own sing-box executable under `%LOCALAPPDATA%\Rovia\bin` on
Windows. If the binary is missing, the next connection downloads the latest
stable package from the official SagerNet GitHub release, verifies the SHA-256
digest published by GitHub, and installs it atomically. `ROVIA_SING_BOX` remains
available as an explicit override.

## Desktop

After building the solution, launch Desktop from the repository root.

```text
dotnet run --project src/Rovia.Desktop --configuration Release
```

Desktop uses the Windows display language (Chinese or English fallback) and
honors `ROVIA_DATA_DIR`. Use **Ctrl+F** to filter routes by name, protocol or
endpoint. Select **Automatic** to favor stability, or choose a route and
press **Connect**. The session panel shows the live route even when a different
item is selected. Closing the window leaves the host running.

Enable **Stable session** with **Automatic** to defer score-only route changes.
Open **Network tools** for additional controls.

| Panel | What it controls |
| --- | --- |
| **Task sessions** | Inspect and stop an individual foreground session. |
| **App routing** | Assign proxy, direct or block by executable name for the next sing-box connection. |
| **Kill switch** | Inspect and manage the persistent Windows guard for one executable path. |
| **Privacy & timing** | Review diagnostic paths and service response measurements. |

**Test latency** checks TCP or QUIC handshakes per node. **Speed test** separately
measures latency and throughput through the active connection. Status and
disconnect remain available during a test. The host discards outdated
measurements after a switch. Desktop flags sessions it cannot confirm.

A one-time subscription import upserts the batch in a single write. Select
**Save and refresh in automatic mode** to retain the provider. The automatic
host checks for due providers every five minutes. The default refresh interval
is six hours. Empty, wholly invalid or oversized responses (over 4 MiB) leave
existing routes intact. Partial feeds can replace a provider's routes with the
valid entries. Manage saved providers with the `subscription-*` commands.

## Codex and existing proxies on Windows

Use [Task readiness](docs/TASK-READINESS.md) to test your service dependencies.
For example, with a trusted local Windows proxy and a saved `coding` plan,
preview the launch before sending any requests.

```text
rovia run --system --workload coding --dry-run --json -- codex.exe exec
```

Use `--active` for a connected Rovia system proxy. Review the
[Codex routing guide](docs/AI-CLI.md#codex-on-windows) and
[Windows validation results](docs/LIVE-VALIDATION.md) for scope and limitations.

## Current status

Health checks measure TCP or QUIC reachability for ranking. Connection activation
separately verifies HTTP egress. The automatic host monitors routes every
30 seconds, refreshes due subscriptions and detects backend exits.
Network address and availability changes trigger immediate reevaluation.
One unavailable provider does not block other due subscription refreshes.
The host runs as a user process without startup registration.

TUN configuration is opt-in. Elevated TUN coverage, crash recovery across
real network changes and sleep/resume behavior require separate validation.
This repository has no mobile VPN bridge.

Node credentials and saved subscription URLs use Windows DPAPI for the
current user. Legacy subscription URLs are replaced with source IDs in node
metadata when the repository opens. Existing provider files migrate when
the protected store reads or writes them. Back up data before upgrading.
Older versions cannot read protected provider URLs.

Generated proxy-core configs are removed after disconnect and during
interrupted-session recovery. Node labels, hosts and other metadata can
remain readable. Diagnostic archives contain selected runtime fields and
event counts. Inspect them before sharing. A successful probe describes only
the path tested and cannot establish application-wide traffic coverage.

## Non-goals

Rovia delegates proxy protocols and transport to existing backends. It
does not provide its own VPN service or relay infrastructure.
