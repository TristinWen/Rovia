# Rovia automation API

Use `rovia capabilities --json` to discover the commands in a build.
The JSON commands below control the shared desktop host. Use a task session
when only one child process should inherit proxy settings.

For per-task network checks, see [Task readiness](TASK-READINESS.md).
Use `workloads --json` and `workloads show <name> --json` to map slots,
then `preflight --profile auto --workload <name> --dry-run --json` to
inspect the proposed check. A live check contacts configured services.
A historical simulation never grants permission to start a child.

## JSON controls

```text
rovia status --json
rovia list --json
rovia connect <node-id> --dry-run --json
rovia connect-auto --dry-run --json
rovia disconnect --wait --dry-run --json
rovia history --json --operation-id 5af6b464b6b5479d957fd7cdf4a067e2
```

| Command | Behavior |
| --- | --- |
| `capabilities` | Lists supported operations, mode compatibility, preview flags and MCP tools. |
| `list` | Returns opaque node handles, protocols and backend families. |
| `status` | Reads local runtime status without starting a measurement. |
| `history` | Returns the latest 20 route changes and 20 health samples without free-text reasons. |
| `probe`, `rank` | Actively probe configured routes. Ranking includes scores and measured health. |
| `diagnose` | The default check sends parallel HTTPS requests through the active loopback proxy. It skips local DNS inspection (`dnsProbe=skipped`, `dnsResolved=null`). Use `network-diagnose` for an explicit local resolver and connectivity check. |
| `speed-test` | Measures latency and download throughput through the active route. |
| `connect <node-id>`, `connect-auto` | Start the detached host. These can change Windows proxy settings or routes. |
| `disconnect` | Requests shutdown. Add `--wait` to wait up to 15 seconds for the acknowledged host and backend processes to exit. An already stopped host succeeds. |

For these connection commands, `--dry-run` validates local inputs and reports
planned changes without launching a host, refreshing subscriptions or probing
endpoints. A plan cannot predict live connectivity. Use the `route_` handle
from `list` with `connect`. The handle conceals the original ID and remains
stable across address fallbacks. The handle grants no additional access.

### Schema 1

Each invocation writes one JSON object to standard output. The schema version
is independent of the Desktop runtime protocol. A stopped host returns a
successful status response like this one.

```json
{
  "schemaVersion": 1,
  "operation": "status",
  "operationId": "5af6b464b6b5479d957fd7cdf4a067e2",
  "sessionId": null,
  "state": "stopped",
  "result": { "isRunning": false },
  "error": null
}
```

- Supply a UUID with `--operation-id` to correlate requests. The CLI emits 32
  hexadecimal digits. Reusing an ID does not deduplicate a command.
- A `host_` session ID identifies the shared runtime instance for comparison.
  It cannot select a task session. Always check status after a timeout.
- Running status includes the backend, traffic mode, remote DNS routing,
  failover state and measurement age. The DNS field describes backend settings.
  It cannot establish the DNS path of every application. Xray reports its
  backend default. The system proxy covers applications that honor it.
- Durations use numeric milliseconds, throughput uses Mbps, success rates
  range from 0 to 1 and timestamps use UTC. Missing measurements use null.
- Exit 0 indicates success, including `planned` and `partial` results.
  Exit 2 indicates an error with `code`, `message` and `retryable`.
  Use the code for decisions. For example, defer `busy`, recheck `timeout`,
  and fix `invalid_arguments` before retrying. Avoid blindly repeating changes.

## Read-only MCP over stdio

Configure a local MCP client with the path to the Rovia CLI executable and
the arguments `["mcp", "--stdio"]`. The process uses newline-delimited UTF-8
JSON-RPC on its standard streams. It opens no TCP listener. Use
`initialize`, send `notifications/initialized`, then use `tools/list` and
`tools/call`. The server accepts `ping`. Closing stdin ends the session.

| Tool | Data |
| --- | --- |
| `rovia_status` | Shared host status and existing measurements |
| `rovia_list` | Redacted route catalog |
| `rovia_paths` | Up to 32 active sessions with partial TCP path observations |
| `rovia_incident` | Latest local session timeline with bounded events |
| `rovia_history` | Recent bounded health and switch history |
| `rovia_capabilities` | CLI capabilities and the separate MCP allowlist |

Every tool takes an empty argument object. The server rejects other tool
names and nonempty arguments. No tool starts a network probe, imports a
secret, changes a route or executes a command. Catalog reads skip storage
migration. Tools never return node labels, raw addresses, share links,
stored credentials or backend log messages.

```json
{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"rovia_status","arguments":{}}}
```

The text content contains the JSON envelope described above. Clients using
the 2025-06-18 or 2025-11-25 protocol also receive `structuredContent`.
Tool failures set `isError`. Invalid requests return JSON-RPC errors.
Requests are limited to 65,536 UTF-16 code units per line and 24 nesting
levels. Use non-sensitive request IDs because the server echoes them.
