# Rovia development handoff

Read this with [README.md](README.md) for the current Windows implementation.
The [developer and AI CLI guide](docs/AI-CLI.md) describes task sessions,
stable routing, guard recovery and the limits of each mode.

## Task readiness

[Task readiness](docs/TASK-READINESS.md) ties the desktop and CLI to a
single launch decision. The implementation spans six stages.

1. Versioned local workload files declare one to six distinct service
   dependencies and inclusive first-byte and optional stream-gap budgets.
2. Each trial probes the same verified loopback endpoint concurrently,
   then verifies the backend identity again before publishing any result.
3. The CLI supports offline discovery and previews, standalone preflight,
   and a freshly checked single child launch. Startup and cancellation
   belong to the foreground task.
4. At most 32 local receipts support offline comparison under changed
   budgets. They can be disabled or cleared and never authorize a launch.
5. Desktop offers a bilingual editor, service-level results, cancellation
   and offline replay from the sidebar.
6. Synthetic service and backend fixtures, actual child processes and
   headless UI tests cover rejection, fallback, identity loss, cancellation,
   privacy and offline replay. Production service timings and operating
   system traffic coverage require separate measurements.

## Architecture

| Project | Responsibility |
| --- | --- |
| `Rovia.Core` | Models, rolling health, scoring, selection, hysteresis and failover |
| `Rovia.Config` | Link parsing, subscription refresh, node storage, routing and application rules |
| `Rovia.Backends` | sing-box and Xray configuration, binary provisioning and process lifetime |
| `Rovia.Runtime` | Shared monitoring, task sessions, diagnostics, control pipes and history |
| `Rovia.Platform.Windows` | Proxy snapshots, credential protection, job objects and firewall rules |
| `Rovia.Cli` | Detached host, foreground launcher, text and JSON commands, local MCP server |
| `Rovia.Desktop` | Chinese and English Avalonia UI backed by the same CLI and runtime contracts |

## Architecture constraints

- `Rovia.Core` must not reference Config, Backends, Runtime, Desktop, or platform APIs.
- Parsers convert external formats only into `ProxyNode`.
- Backend adapters convert Core models into backend configuration.
- TUN and system proxy behavior belong to platform/runtime layers, not Core.
- Desktop and CLI must control the same runtime contracts.
- Never log complete UUIDs, passwords, tokens, subscription contents, or credentials.
- Prefer deterministic, explainable routing over machine learning.
- Preserve stability weighting above small latency improvements.
- Keep thresholds in policy objects rather than magic numbers.
- Align related C# declarations and assignments where it improves readability.
- Add a concise XML summary to each class.

## Routing and subscriptions

- Each ranking uses one repository snapshot and up to eight concurrent TCP
  probes by default. Cancellation discards incomplete batches. Stability,
  latency, jitter and failures contribute to deterministic ordering.
- The automatic host reevaluates routes on network changes and at 30-second
  intervals. Stable mode defers score-only switches. A replacement needs an
  HTTP egress check. If it fails, Rovia tries the previous route and verifies
  that route again. Existing streams can break during either transition.
- Manual startup honors explicit fallback groups. TLS WebSocket address
  alternatives are resolved on demand while preserving TLS and HTTP identity.
- sing-box supports the implemented VLESS, Trojan, VMess and Shadowsocks
  mappings. [Xray handles VLESS XHTTP](docs/XHTTP-STABILITY.md). Xray rejects
  TUN, a saved `routing.json` file and active application rules. These policies
  require a compatible sing-box route.
- Domain, suffix, CIDR and process rules from `routing.json` precede
  application rules in `applications.json`. Exact executable names select
  proxy, direct or block on the next connection. This affects traffic
  received and matched by sing-box.
- Plain-text and Base64 imports deduplicate routes. A saved provider refresh
  preserves edited labels and replaces its own entries atomically. An empty,
  wholly invalid or oversized feed leaves existing entries intact. A partly
  valid feed can replace entries with the valid subset. The automatic host
  checks due providers every five minutes. The default interval is six hours.

## Session ownership

| Scope | Behavior and limits |
| --- | --- |
| Shared host | One per user. A system proxy reaches participating applications. TUN requires an elevated sing-box process and is rejected alongside Cloudflare WARP. |
| Stable session | `connect-auto --stable --dry-run --json` previews policy. Removing `--dry-run` starts the shared host. Unavailable routes can still trigger failover. |
| Foreground task | Each `run` uses a separate loopback proxy and a pinned route. A Windows job groups the launcher, backend and child. Direct sockets and client DNS can follow other paths. |
| Stop | `disconnect --wait --json` waits for the shared host and backend. Adding `--session <task-id>` targets only that task. Closing Desktop leaves the shared host running. |

The shared host checks for port conflicts, tracks backend exits and restores
its proxy snapshot when the active settings still match what Rovia applied.
Startup recovery checks interrupted sessions for orphaned processes,
temporary configurations and pending snapshots. A failed control request
does not establish whether a host is running.

Current-user control pipes handle status, logs and disconnects while a
measurement is running. A route change invalidates the previous speed
sample. Task status reports the age of its startup verification. See
[task ownership and stop semantics](docs/TASK-SESSIONS.md).

## Desktop and automation

Desktop offers masked imports, saved subscriptions, searchable routes,
per-node TCP latency, connection status, diagnostics and manual throughput
tests. **Stable session** applies to automatic selection. **Network tools**
contains four panels.

- **Task sessions** lists foreground sessions and can stop one task.
- **App routing** edits process-name rules for the next connection.
- **Kill switch** manages the separate persistent Windows firewall guard.
- **Privacy & timing** provides traffic path and service response diagnostics.

The [JSON API](docs/AGENT-API.md) uses a separate schema version from
`runtime-info`. Opaque route handles let a caller select a saved node without
receiving its label or host. MCP over stdio exposes only capabilities,
status, the route catalog and recent history. It has no mutation, probe or
arbitrary execution tool.

## Credentials, recovery and diagnostics

- Node credentials and subscription URLs use current-user Windows DPAPI.
  Legacy stores can migrate on access. Back up data before upgrading.
  Labels, hostnames, application rules and diagnostic target files can
  remain readable. Keep secrets out of filenames, aliases and command arguments.
- JSON imports read one line from redirected stdin. Configuration and link
  export require interactive confirmation to reveal sensitive values.
  Diagnostic archives contain selected state and event counts. Review the
  contents before sharing.
- The [Windows guard](docs/AI-CLI.md#application-rules-and-windows-guard)
  requests a persistent non-loopback outbound block for one executable
  path across users. It survives disconnection. To remove it, use the
  original full path and `guard disable <path> --confirm` as administrator.
  A rule read-back cannot prove effective traffic blocking. Helper processes,
  OS DNS and local proxy relays are outside its scope.
- [Service timing](docs/SERVICE-DIAGNOSTICS.md) reports response headers,
  first body byte and stream read gaps from named HTTPS health targets.
  Generic connectivity and a short sample cannot establish model performance.
- [Privacy diagnostics](docs/PRIVACY-CHECKS.md) distinguish configuration
  inspection from explicit IPv4, IPv6, DNS, UDP and QUIC tests. System-path
  tests can reveal a public IP or resolver to configured responders.

## Validation boundaries

The optional installed sing-box check requires `ROVIA_SING_BOX_TEST_PATH`.
Synthetic nodes, local control pipes, loopback responders, simulated firewall
settings and headless Desktop tests exercise individual components. They
cannot establish elevated TUN behavior, real firewall enforcement, DNS
coverage across clients, or uninterrupted connectivity through crashes,
sleep, resume or network changes.

The Windows build runs as a user process without startup registration.
The repository contains no Android or iOS VPN bridge. [Android architecture
notes](docs/ANDROID.md) describe the native boundary. Hysteria2 and TUIC
have enum values without parsers or adapters. Same-node performance
comparisons between sing-box and Xray are unavailable.

The local `rovia rank` comparison used Release builds from `3f0e612` and
`c512270`, synthetic DPAPI-protected nodes on one loopback TCP listener
and a separate CLI process per run. After one warm-up the median of three
runs was 715 ms vs 190 ms for 60 nodes and 2,202 ms vs 192 ms for 120 nodes.
This measures local ranking and process overhead. Internet throughput and
end-to-end latency require separate measurements.

Keep real node data outside Git under `%LOCALAPPDATA%\Rovia`.
Credentials and generated binaries must never be committed.

## New-machine setup

Use the following tools for a Windows development build.

- Git
- .NET 8 SDK
- Windows x64 for the current Desktop publish target

```text
git clone https://github.com/TristinWen/Rovia.git
cd Rovia
dotnet restore Rovia.sln
dotnet build Rovia.sln --configuration Release
dotnet test Rovia.sln --configuration Release --no-build
```

Create a self-contained Windows package from the repository root.

```text
dotnet publish src/Rovia.Desktop/Rovia.Desktop.csproj --configuration Release --runtime win-x64 --self-contained true --output publish/win-x64
```

Run `publish/win-x64/Rovia.Desktop.exe` or use `publish/win-x64/rovia.exe`
from a terminal. Keep the entire publish directory. The
Desktop starts `runtime/rovia.exe`, which requires the files beside it. sing-box is
installed on first connection under `%LOCALAPPDATA%\Rovia\bin` from the official
release after SHA-256 verification.

## Handoff checklist

List the optimization items before each round. Complete the agreed items
together and keep each independently verifiable change in its own commit.
Push each item to the working branch and leave the default branch unchanged
unless a merge is requested.

Use this checklist for each commit.

1. Ensure no credentials, local node files, binaries, publish output, or logs are staged.
2. Run the narrowest relevant tests, then the full build/tests before handoff.
3. Confirm port 2080 is not unexpectedly listening after runtime tests.
4. Confirm the original Windows proxy was restored after system-proxy tests.
5. Use an English Conventional Commit with a useful bullet-list body.
6. Push the commit and leave a clean worktree.

Update this file in the same commit as changes to implementation or validation status.

## Delivery log

- R6 · Use a fresh UDP relay for the second pinned HY2 handshake. Verify local HY2 and TUIC against matching and mismatched pins.
- R7 · Inspect common proxy overrides, listeners and network indicators using doctor --json.
- R6 · Offer --deny-direct for isolated workload checks. Keep block rules and the shared profile intact.
- R8 · Observe task TCP paths and process-tree resource use on Windows without retaining addresses.
- R11 · Add opt-in observation and preference modes with seven-day decay. Recheck fresh routes and keep child outcomes separate from network results.
- R7 · Preview or explicitly repair narrow Codex overrides with guarded undo.
- R8 · Expose live TCP samples and process-tree resource totals via paths --json.
- R9 · Snapshot and restore the active profile without overwriting application rules.
- R14 · Restrict .rovia.yaml to local service aliases and timing limits. Add offline check and explicit workspace selection for preflight and run.
- R8 · Tolerate Windows marker contention during concurrent session inspection.
- R9 · Explain, compare and test routing policies offline with explicit indeterminate results.
- R7 · Review network diagnostics and encrypted repair previews in Desktop.
- R12 · Preview per-session policies and limit child lifetime independently of startup. Require explicit acknowledgement of Windows proxy overlap and retain Codex override checks.
- R10 · Keep bounded, local task timelines with event codes and optional recording.
- R10 · Track TCP observations and process outcomes for isolated and borrowed sessions. Honor history opt-outs without starting clients during previews.
- R9 · Compare rule effects and review snapshots in the bilingual Route Lab.
- R9 · Document route fixtures, isolated checks and snapshot scope.
- R13 · Pin existing TCP streams to their original listener while newly accepted streams can change routes.
- R8/R10/R12 · Show sampled TCP paths, resource totals and process outcomes in the task center. Confirm single-session stops and history removal before changing state.
- R15 · Publish a checked win-x64 archive with a hash sidecar and explicit signing mode.
- R13 · Verify the standby backend before use and allow one-way failover for new connections.
- R6 · Prevent duplicate initialization and settings rewrites on tray restore.
- R6 · Check native Windows notification registration, restore and cleanup in an isolated fixture.
- R13 · Require distinct named routes and validate workload eligibility on both endpoints. Record promotion events and never replay a client or attribute mixed runs to one node.
- R15 · Reduce Windows sampling overhead with verified per-process counter reads.
- R10 · Exercise CLI session filtering and incident data boundaries.
- R13 · Verify Windows relay socket ownership before forwarding client bytes.
- R10 · Document TCP evidence coverage and task event retention.
- R12/R13/R14 · Validate local project aliases and preview scoped Codex launch options. Generate quoted PowerShell commands without auto-launching project code.
- R11 · Review route evidence and manage preferences and history in the desktop task center.
- R15 · Advertise task and workspace options in CLI capabilities and help. Expose bounded live observations and the last timeline through passive MCP calls.
- R15 · Keep status updates every three seconds while the window is hidden. Resume normal refresh and retained log reads when the window returns.
- R10 · Observe opt-in Codex JSONL event codes while forwarding the original stdout bytes.
- R11 · Keep Wi-Fi and Ethernet trial histories separate without identifying networks. Avoid learning from a session that changes network class or disables memory.
- R15 · Describe local diagnosis, project declarations, evidence and standby costs. Document explicit recording controls and limits of proxy coverage.
- R15 · Separate real task outcomes from TCP evidence and loopback experiments. Record test limits, promotion timing and measured process costs.
- R15 · Keep validation feedback next to the action buttons. Fit long session commands within the default planner window.
- R15.1 · Distinguish cancelled tasks on desktop and keep them out of route scores.
- R15.1 · Discard earlier health failures and probe again after a long polling pause.
- R15.1 · Reject standby verification results that outlive the elapsed time budget.
- R15.1 · Separate stream and first-byte trials, omitting partial failed timings from latency summaries.
- R15.1 · Require recent trial evidence and explain eligibility in the desktop and CLI.
- R15.1 · Report prolonged gaps even when the TCP sampler repeatedly returns no data.
- R15.1 · Exercise local proxy disconnects, opt-out, IPv4, IPv6, DNS and QUIC with loopback canaries.
- R15.1 · Recheck the first miss after two seconds while keeping healthy probes thirty seconds apart. Require two failures and a fresh standby verification, then restore the normal cadence.
- R15.1 · Use the recent P95 of the slowest service to distinguish consistently reliable routes with a clear latency difference.
- R15.1 · Recognize the approval flag while requiring explicit JSON output for event capture. Explain separate Codex processes, standby recovery and the limits of noninteractive approval.
- R15.1 · Pool process tree rows and retain fresh process identity checks on every sample.
- R15.1 · Reuse dual-stack TCP buffers with bounded reads and clear them before returning to the pool.
- R15.1 · Hand the verified public key to the exact node once within eight seconds of ranking. Keep sing-box pin enforcement and test a closed QUIC listener, changed profiles and repeat launches.
- R15.1 · Distinguish local output and cleanup errors from an interrupted transport. Retain unavailable receipts for inspection without awarding or penalizing the route.
- R15.1 · Respect cancellation when the child exits in the same poll without masking route or cleanup errors.
- R15.1 · Ignore stale results when a long pause occurs inside a standby probe and recheck immediately.
- R15.1 · Set the R15.1 release version in one place and derive the archive and quick start labels. Check the desktop and both CLI versions before writing the package and SHA-256 file.
- R15.1 · Finish certificate verification before allowing up to eight slow native closes to drain asynchronously. Wait up to 400 ms for normal shutdown and apply backpressure when the drain limit is reached.
- R15.1 · Separate the thirty-minute baseline from the shorter patch and Codex checks. Report resource samples, fault recovery and routing gains with the limits of local leak tests.
- R15.2 · Reject late HTTP successes after cancellation or timeout and preserve unsuccessful response classifications.
- R15.2 · Preserve standby transitions and failure evidence in bounded timelines during long Codex sessions.
- R15.2 · Allow a verified cutover to retire stalled streams without replay while keeping graceful switches available.
- R15.2 · Confirm a missed HTTPS heartbeat over fresh connections while verifying the backup against the complete workload. Keep full health checks, reject stale decisions and retire old streams only on confirmed transport loss.
- R15.2 · Run both checks concurrently after startup and require both results on the same verified backend. Keep startup egress ahead of service requests and test independent failures of each gate.
- R15.2 · Make fast checks the default for explicit standby and allow opting out without disabling workload checks. Expose the selected mode and heartbeat interval in launch previews and validate flag placement.
- R15.2 · Show fast failover and its traffic cost in the session planner, with matching previews and copied commands.
- R15.2 · Use a responding verification target for later heartbeats on the same primary. Keep endpoint selection local to the session and cover a provider-specific outage.
- R15.2 · Document fast and low-traffic launch commands and the additional HTTPS checks. Distinguish route promotion from application recovery and describe when connections close.
- R15.2 · Identify fast failover builds as version 15.2.0 across the desktop and CLI. Update the portable archive and integrity check examples without replacing R15.1.
- R15.2 · Compare route cutover, fresh HTTPS and verified Codex responses on the same workload. Document the packet loss boundary, short interruption checks and limits of automatic recovery.
- R15.3 · Keep the configured loopback port available to applications that pin their proxy. Request TUN activation once and acquire the system proxy lease only after egress verification.
- R15.3 · Use the same listener setting for both backends and offline diagnostics. Cover occupied and released ports and validate combined host ownership.
- R15.3 · Check the listener and accepted socket ownership before each HTTPS sample. Record gaps and resource use across logins without retaining connection details.
- R15.3 · Preserve the literal category suffix in imported v2rayN rule profiles. Retain the source allowlist and reject path components.
- R15.3 · Open in the notification area and attach to a running host without reconnecting. Support explicit stable automatic startup and combined TUN and system proxy mode.
- R15.3 · Read the supported VLESS and pinned HY2 database rows without writing to the original database. Pass links through stdin and verify protected storage and active rule counts before activation.
- R15.3 · Opt in to adopting a matching numeric loopback endpoint after transport verification. Preserve the original behavior for other ports, PAC settings and regular sessions.
- R15.3 · Try the selected healthy node first and retain the order of remaining candidates. Leave automatic verification and fallback in place when the preferred node is absent or offline.
- R15.3 · Wait for v2rayN to release its verified listener and test Rovia before enabling login startup. Keep UAC consent for TUN and restore the original client on a failed handoff.
- R15.3 · Ship combined listener mode with stable startup and tray attachment. Keep desktop and command line product versions aligned.
- R15.3 · Reject mismatched parent processes and unrelated loopback listeners. Confirm the host disconnects before restarting the previous client and restoring the proxy.
- R15.3 · Require matching host, backend, listener, session identity and Windows proxy settings for read-only status. Allow active proxy tasks without granting management access or claiming live route health.
- R15.3 · Bind the task listener before starting either upstream transport. Reject early connections and release the reserved port if either route fails verification.
- R15.3 · Resolve the managed entry point only for framework-dependent launches. Keep standalone and portable hosts independent of embedded assembly locations.
- R15.3 · Include read-only host verification and early standby listener reservation. Allow the primary installer to accept either tested R15.3 build.
- R15.3 · Document the Windows startup prompt, verified 10808 handoff and measured Codex workflow. Separate initial acceptance from the week of background samples and state the limits of the rollback checks.
- R15.3.1 · Validate the active listener before showing read-only status and skip privileged log polling. Separate tray and management activation and explain controls in both languages.
- R15.3.1 · Limit the elevated action to a fixed installed host with a clean process environment and interactive logon. Reuse a verified live session and test identity, occupied ports and bounded network retries.
- R15.3.1 · Launch the tray as the interactive user without requesting a second connection. Respect the observation lock, original deadline and manual stop marker.
- R15.3.1 · Disable only the verified user task and remove its matching startup shortcut. Keep the existing core path and open the new management UI without reconnecting.
- R15.3.1 · Package only the approved startup scripts and reject file links. Include the login actions in the existing per-entry integrity check.
- R15.3.1 · Create the expected destination before extracting the newly bundled actions. Keep entry-by-entry verification enabled for all packaged PowerShell files.
- R15.3.1 · Verify the archive, protected installation and unchanged listener before activating sign-in. Switch shortcuts only after the real task reuses the live host and preserve the running sampler.
- R15.3.1 · Describe login scope, protected management, rollback and the observation deadline. Record tray reuse and distinguish proxy continuity from verified Codex task completion.
- R15.3.1 · Verify the scheduled task reused the active tunnel and repeated startup kept one tray and sampler. Record the installed Codex workflow and distinguish live checks from a cold Windows sign-in.
- R15.3.1 · Use native Windows approval for the installed Open action and preserve startup and rollback shortcuts. Repair existing management links without restarting the tunnel and reject unrelated targets.
- R15.3.1 · Use the existing admin window activation event before asking Windows to start a new instance. Keep the desktop helper unprivileged and report launch failures without changing the proxy.
- R15.3.1 · Minimize and restore the management window twice against an isolated control pipe. Verify activation leaves the host connected and one button click requests a single disconnect.
- R15.3.1 · Distinguish the read-only tray from the management window and document shortcut repair. Describe the live restore check and the isolated disconnect test without claiming a production outage.
- R15.3.1 · Normalize colored core messages before storing errors and publishing live logs. Keep connection identifiers and diagnostic text intact when detecting error severity.
- R15.3.1 · Normalize terminal codes from older hosts when displaying desktop entries. Skip empty formatting lines and preserve plain application messages.
- R15.3.1 · Report a competing system proxy separately from a control pipe permission failure. Keep connection controls disabled until the host is independently verified.
- R15.3.1 · Keep installation, window activation and old sign-in shortcuts from automatically connecting. Require a protected per-user opt-in and recheck competing proxies, listeners and opt-out before retrying.
- R15.3.1 · Read the actual task, user shortcut and consent marker before reporting sign-in state. Apply only explicit changes with Windows approval and unwind incomplete activation.
- R15.3.1 · Show sign-in state and explain the impact on TUN and port 10808 before enabling. Refresh after cancellation and allow inconsistent startup entries to be disabled.
- R15.3.1 · Require an inactive host and disarmed sign-in entries before replacing a rolled-back package. Keep a protected backup, restore interrupted updates and verify off without launching the desktop.
- R15.3.1 · Explain the sign-in switch, explicit consent and how to distinguish a saved mode from an active TUN. Record the rollback timeout, independent Xray checks and disabled state after the update.
- R15.3.1 · Point read-only and proxy conflict hints to Run as administrator on the same app. Keep the tray and window guidance consistent without a separate management launcher.
- R15.3.1 · Keep legacy management launchers opt-in and retain the manual rollback action. Document how to use one desktop icon without enabling automatic takeover.
