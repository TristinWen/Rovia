# Rovia

Rovia is a reusable intelligent proxy routing engine that monitors, scores,
selects, and fails over between proxy routes while delegating protocol transport
to existing backends such as sing-box and Xray.

See [ROADMAP.md](ROADMAP.md) for architecture constraints, current limitations,
new-machine setup, prioritized milestones, and handoff requirements.
See [docs/ANDROID.md](docs/ANDROID.md) for the native Android architecture and
release path.
See [docs/AI-CLI.md](docs/AI-CLI.md) for the planned agent interface and its
privacy and traffic coverage tests. The proposed commands are not available yet.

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

The dependency direction is intentionally constrained:

- `Rovia.Core` contains reusable domain and routing logic and has no project dependencies.
- `Rovia.Config` parses external configuration into Core models.
- `Rovia.Backends` adapts Core abstractions to external proxy backends.
- `Rovia.Cli` is a validation host for the reusable libraries.

## Features

- Backend-independent domain models and a reusable high-level routing engine.
- VLESS parsing for TLS, Reality, flow, WebSocket, HTTP, HTTPUpgrade, and gRPC parameters.
- Trojan, VMess, and SIP002 Shadowsocks parsing and sing-box mapping.
- Plain-text and Base64 subscription import with stable deduplication.
- Durable local JSON storage with unknown share-link parameters preserved.
- Concurrent TCP health probes (default limit of eight) with rolling success, failure, latency, and jitter metrics.
- Deterministic stability-first scoring, hysteresis, and emergency failover.
- Startup transport fallback with real proxy-egress verification before activation.
- Deterministic sing-box configuration and managed process lifecycle.
- A CLI for importing, inspecting, probing, ranking, and connecting nodes.
- A controllable runtime host with automatic monitoring and route history.
- Safe Windows system proxy activation with previous-setting restoration.
- Optional transparent TUN capture for applications that ignore system proxies.
- A bilingual Avalonia client with searchable routes, per-node TCP latency and live session metrics.
- Automatic Xray selection for VLESS XHTTP, including bounded XMUX reuse profiles for long streams.
- Memory-only live backend traffic logs, selected-connection deletion, and explicit
  display of the active proxy core in Desktop.
- Desktop/runtime protocol validation that prevents stale packaged CLI binaries
  from starting an incompatible connection.

## Build and test

Rovia requires the .NET 8 SDK. A compatible `sing-box` executable is additionally
required for `connect` and `connect-auto`.

```text
dotnet build Rovia.sln --configuration Release
dotnet test Rovia.sln --configuration Release
```

## CLI

```text
rovia import <share-link>
rovia list
rovia remove <node-id>
rovia subscription-add <name> <url>
rovia subscription-list
rovia subscription-refresh [subscription-id]
rovia subscription-remove <subscription-id>
rovia probe
rovia rank
rovia check-config <node-id>
rovia connect <node-id>
rovia connect-auto
rovia status
rovia speed-test
rovia diagnose
rovia network-diagnose [host] [port]
rovia history
rovia export-diagnostics [output.zip]
rovia disconnect
```

`import` accepts VLESS, Trojan, VMess and Shadowsocks links. Share links and
subscription URLs can contain secrets. Command arguments may appear in shell
history. For interactive use, paste the value into the masked Desktop dialog.
`check-config` and `xhttp-profiles` print sensitive configuration or share links.
Keep their output out of AI conversations, issue reports and shared terminals.

`connect` starts a detached runtime host that owns the compatible proxy core and exposes a local proxy at
`127.0.0.1:2080` by default. It verifies real HTTP egress before changing the
Windows system proxy. The runtime remains active after the invoking CLI or Desktop
window exits. Use `disconnect` for an orderly shutdown;
the exact previous system proxy configuration is then restored.
Set `ROVIA_SING_BOX` to a custom executable path, `ROVIA_LISTEN_PORT` to change
the endpoint, or `ROVIA_DATA_DIR` to relocate local state.

Before connecting, `network-diagnose` checks the selected endpoint's DNS, each
resolved IP address, TCP 443, normal TLS certificate validation, and the configured
WebSocket upgrade when applicable. In Desktop, select a node and press **Diagnose**
while disconnected to run the same preflight. This distinguishes a server or
configuration failure from a network path that resets WebSocket connections.

Set `ROVIA_MODE=tun` before connecting to enable transparent TUN capture. TUN
normally requires an elevated Windows process and does not modify the Windows
HTTP proxy. The default `system-proxy` mode remains safer for ordinary browsing.
When Cloudflare WARP is active, Rovia requires `system-proxy` mode to avoid two
competing TUN interfaces. This lets Rovia use the existing WARP network path without
changing, hiding, or bypassing the underlying network policy.

For TLS WebSocket nodes, startup first tries the configured hostname and then its
currently resolved IPv4/IPv6 edge addresses. The original TLS server name and
WebSocket `Host` are preserved, so this is normal endpoint failover rather than
traffic concealment. It can recover when one Cloudflare edge path is unhealthy.

If a server exposes multiple standard transports, import each valid share link and
add the same `rovia-fallback-group` query value to them. A manual connection tries
the selected node first, then only the explicitly grouped alternatives. For example,
the WebSocket and gRPC links for one service can both include
`rovia-fallback-group=office`. Rovia accepts a candidate only after real proxied HTTP
egress succeeds; it never guesses unsupported server transports.

Standard sing-box HTTP transport is fully mapped, including `host`, `path`,
`method`, `idleTimeout`, and `pingTimeout` share-link parameters. With TLS enabled,
it uses the normal HTTP transport over TLS supported by sing-box. Client and server
settings must match; adding `type=http` to an existing WebSocket-only link does not
create a server endpoint and is not a guarantee that traffic will be treated as
ordinary browser HTTPS by a managed network.

Optional routing and DNS policy lives in `%LOCALAPPDATA%\Rovia\routing.json` (or
under `ROVIA_DATA_DIR`). Rules are evaluated in order and deterministically mapped
to sing-box `route`, `direct`, or `reject` actions. For example:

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

The sing-box adapter uses the proxy for remote DNS by default. Xray does
not apply this policy file. A matcherless rule is rejected instead of silently
capturing all traffic.

`speed-test` warms the proxy connection, reports the median of three application
latency samples, and streams at most 512 KB for up to 3 seconds to estimate download throughput. It is
manual by design so periodic route monitoring does not consume significant data.

`history` shows the newest bounded health samples and route changes, including
whether a switch was caused by failure or by a score improvement large enough to
cross the configured hysteresis threshold. The same latest switch reason appears
in Desktop runtime status.

VLESS XHTTP nodes use a verified official Xray binary because sing-box does not
support that transport. Run `rovia xhttp-profiles <node-id>` to generate Default,
LongStream, and explicit WS fallback links. See [docs/XHTTP-STABILITY.md](docs/XHTTP-STABILITY.md)
for parameter boundaries, validation, rollback, and the Worker-side work that must
remain in the EdgeTunnel repository.

Rovia manages its own sing-box executable under `%LOCALAPPDATA%\Rovia\bin` on
Windows. If the binary is missing, the next connection downloads the latest
stable package from the official SagerNet GitHub release, verifies the SHA-256
digest published by GitHub, and installs it atomically. `ROVIA_SING_BOX` remains
available as an explicit override.

## Desktop

Build and launch the lightweight desktop shell after building the solution:

```text
dotnet run --project src/Rovia.Desktop --configuration Release
```

Desktop uses the Windows display language (Chinese or English fallback) and
honors `ROVIA_DATA_DIR`. Use **Ctrl+F** to filter routes by name, protocol or
endpoint. Select **Automatic** to favor stability, or choose a route and
press **Connect**. The session panel shows the live route even when a different
item is selected. Closing the window leaves the host running.

**Test latency** checks TCP reachability per node. **Speed test** separately
measures latency and throughput through the active connection. Status and
disconnect remain available during a test. The host discards outdated
measurements after a switch. Desktop flags sessions it cannot confirm.

A one-time subscription import upserts the batch in a single write. Select
**Save and refresh in automatic mode** to retain the provider. The automatic
host checks for due providers every five minutes. The default refresh interval
is six hours. Empty, wholly invalid or oversized responses (over 4 MiB) leave
existing routes intact. Partial feeds can replace a provider's routes with the
valid entries. Manage saved providers with the `subscription-*` commands.

## Current status

Rovia is a functional Core, runtime, CLI, and Desktop prototype. sing-box supports
the implemented VLESS, Trojan, VMess, and Shadowsocks models. Health checks measure TCP
reachability for ranking, while connection activation separately verifies HTTP
egress. The detached runtime host monitors routes every 30 seconds, refreshes due
subscriptions, detects repeated backend exits, and applies policy-controlled
switching. Network address/availability changes trigger immediate re-evaluation,
and one unavailable provider does not block other due subscription refreshes. The
host is not yet registered as an operating-system service or startup task.

TUN configuration is opt-in and validated against sing-box, but requires an
elevated Windows process for real traffic capture. Mobile platform VPN bridges,
Hysteria2/TUIC parsing and per-task agent sessions remain future milestones.

Node credentials and saved subscription URLs use Windows DPAPI for the
current user. Legacy subscription URLs are replaced with source IDs in node
metadata when the repository opens. Existing provider files migrate when
the protected store reads or writes them. Back up data before upgrading.
Older versions cannot read protected provider URLs.

Generated proxy-core configs are removed after disconnect and during
interrupted-session recovery. Node labels, hosts and other metadata can
remain readable. Inspect diagnostic archives before sharing, including logs
and runtime messages. System proxy mode covers applications that respect
those settings. Real TUN and leak testing remain open.

## Non-goals

Rovia is not a VPN protocol, proxy server, complete GUI client, or replacement
for protocol implementations provided by sing-box or similar backends.
