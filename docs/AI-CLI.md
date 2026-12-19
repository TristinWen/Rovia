# Rovia for developer tools and AI clients

Choose the scope before launching a tool. A task is a good starting point
for one proxy-aware program. The shared host affects other applications.

| Scope | Command | Lifetime |
| --- | --- | --- |
| Foreground task | `rovia run --profile auto -- <program>` | A separate loopback proxy stays on one route for the child. |
| Shared host | `rovia connect-auto --stable` | The host stays connected after the CLI or Desktop closes. |
| Read-only inspection | `rovia mcp --stdio` | The MCP process exits when the client closes stdin. |

## Prepare a route

```text
rovia capabilities --json
rovia list --json
```

Schema 1 returns an operation ID and a state with each command result.
Inspect `error.code` on failure. Use the opaque `route_` handles from
`list --json` in automation to avoid copying labels or hostnames.

To add a route, use the masked Desktop dialog or pipe a single line from
a trusted local source into `rovia import --stdin --json`. For an HTTPS
subscription, use `rovia subscription-add --stdin --json`. Append
`--dry-run` to validate input without saving or fetching a feed.
Avoid typing secrets into shell commands or chat. The interactive
`--reveal` option on `check-config` and `xhttp-profiles` displays sensitive
output only after confirmation.

## Check every dependency before launch

See [Task readiness](TASK-READINESS.md) for setting per-service budgets,
testing up to three candidates, and replaying local receipts. An isolated
run with `--workload` requires a fresh pass on the child's own proxy.
A standalone preflight releases the proxy after the check.

```text
rovia workloads --json
rovia workloads show coding --json
rovia preflight --profile auto --workload coding --dry-run --json
rovia preflight --profile auto --workload coding --json
rovia run --profile auto --workload coding -- ai-client chat
rovia receipts --json
```

## Run one task

Replace the example client with an installed executable. Keep Rovia options
before `--`. Only the preview accepts `--json`.

```text
rovia run --profile auto --dry-run --json -- ai-client chat
rovia run --profile auto -- ai-client chat
```

Use `auto`, a `route_` handle from the JSON list, a saved ID or a unique
route name. Inspect the preview for direct rules, DNS behavior and required
permissions. Startup has a 120-second budget by default. Use `--timeout-ms`
before `--` to change it. This budget ends when the child starts.

After an HTTP egress check, the launcher supplies child proxy variables,
clears inherited `NO_PROXY` and leaves the parent environment, Windows proxy,
PAC and TUN alone. The child keeps its terminal streams and exit code.
Rovia writes the task ID to stderr. A backend failure interrupts the task
without replaying its command.

From another terminal using the same data directory, inspect or stop one task.

```text
rovia sessions --json
rovia status --session <task-id> --json
rovia disconnect --session <task-id> --wait --json
```

Use the 32-character task ID. Omitting `--session` targets the shared host.
Task stop waits up to 10 seconds by default. Repeat it after an interrupted
launch to clean up residual task configuration. Desktop also lists and stops
tasks in **Network tools → Task sessions**.

A client can ignore proxy variables. Other local programs can access the
loopback port. Direct sockets, client DNS, UDP and QUIC can follow other
paths. Task mode rejects `--strict`. See [task coverage](TASK-SESSIONS.md).

## Keep a shared route stable

```text
rovia connect-auto --stable --dry-run --json
rovia connect-auto --stable --json
rovia status --json
rovia disconnect --wait --json
```

In Desktop, select **Automatic** and enable **Stable session** before
connecting. Stable mode defers score-only switches while the route remains
usable. Failure can still trigger a replacement. Rovia checks replacement
egress and attempts to restore the previous route if verification fails.
Either switch may interrupt streams. Shared shutdown waits up to 15 seconds
for the acknowledged processes. A `host_` identifier is for comparison only.

## Application rules and Windows guard

```text
rovia apps list --json
rovia apps set client.exe proxy --dry-run --json
rovia apps set client.exe proxy --json
rovia apps remove client.exe --json
```

In **Network tools → App routing**, choose `proxy`, `direct` or `block` by
executable name. Reconnect for changes to take effect.
Explicit `routing.json` rules take priority. Application
rules cover only traffic sing-box receives and can match. Xray rejects
custom routing and application policies.

**Guard persists across disconnects and applies to every Windows user of the
specified executable.** Desktop calls this control **Kill switch**.
It requests a firewall block on non-loopback outbound IPv4 and IPv6.
Use the absolute path to an existing client. Preview first. CLI changes
require an elevated terminal and `--confirm`.

```text
rovia guard enable "C:\Tools\client.exe" --dry-run --json
rovia guard enable "C:\Tools\client.exe" --confirm --json
rovia guard status "C:\Tools\client.exe" --json
```

To recover access, disable the rule using the original path, even if the
client moved. Check for `disabled` afterward.

```text
rovia guard disable "C:\Tools\client.exe" --confirm --json
rovia guard status "C:\Tools\client.exe" --json
```

`configured` confirms rule settings only. `inactive` indicates a firewall
policy limitation. A `conflict` requires administrator review because Rovia
leaves a changed rule untouched. Other local proxies, helper executables and
OS DNS are outside this rule.

## Diagnose a shared session

Open **Network tools → Privacy & timing** or use the commands below.

- [Service diagnostics](SERVICE-DIAGNOSTICS.md) use configured, credential-free
  HTTPS targets. Run `rovia diagnose --target ai-stream --stream --json` to
  measure response headers, first body byte and read gaps. The sample stops
  at EOF, 64 KiB or a timeout. First byte can precede the first model token.
- [Privacy checks](PRIVACY-CHECKS.md) start with `rovia privacy --json`, which
  sends no probes. `rovia privacy --test --json` contacts configured responders.
  System tests can disclose a public address or resolver. Check each path
  independently. An unknown result provides no evidence of coverage.

## Connect an MCP client

Set the local MCP executable to Rovia's CLI and pass
`["mcp", "--stdio"]`. The [JSON and MCP reference](AGENT-API.md) documents
four read-only tools for capabilities, status, route listing and history.
MCP cannot start tasks, import routes, run probes or change Windows settings.
