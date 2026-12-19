# Foreground task routing

`rovia run --profile work --dry-run --json -- curl.exe https://example.org/`
plans the operation without starting a process, making a request or writing the
node repository. A profile is a saved node ID, an opaque route ID from JSON
output, a unique saved name or `auto`. The last option ranks compatible nodes
and tries them until an HTTP egress probe succeeds. An XHTTP profile is
incompatible with a saved routing policy that Xray cannot enforce.

Drop `--dry-run --json` to run the child. The launcher inherits the terminal
streams and preserves the child's exit code. It prints its own IDs and coverage
warning on stderr. It never prints arguments, profile names or backend errors.
Use the child's standard input for sensitive content. Arguments supplied on the
command line remain visible to local process inspection.

Each isolated task starts a separate sing-box mixed or Xray HTTP inbound bound to
127.0.0.1. The child receives HTTP proxy variables and a cleared NO_PROXY.
The launcher leaves the system proxy, PAC, TUN, routes and parent environment
alone. No administrative permissions are required. Other local processes that
know the port can use the loopback proxy. This is not an access-control
boundary.

The default startup budget is 120 seconds. Pass `--timeout-ms 30000` before
`--` to change it. The budget does not limit the duration of a running child.
After launch the route stays pinned. Backend failure interrupts the task and
Rovia never retries the command. Ctrl+C requests cancellation.

## Borrowing an existing listener

On Windows, `run --active` requires a connected Rovia system proxy.
`run --system` explicitly opts into the current trusted local Windows
proxy without importing a node. These options are mutually exclusive with
`--profile`. Both can use the same workload gates. Sessions report
`shared` or `system`, respectively. An external proxy has unknown upstream
routing and DNS. Stopping a borrowed session stops the child and leaves
the existing listener running. Losing the monitored identity interrupts
the task, subject to polling delay. See [Codex on Windows](AI-CLI.md#codex-on-windows).

## Session control

The launcher writes its 32-character session ID to stderr. Control commands
can use the same data directory from another terminal.

```text
rovia sessions --json
rovia status --session <id> --json
rovia disconnect --session <id> --wait --json
```

Status reports when the route was verified and the age of that result. It
does not continuously test the destination. Stop requests go to the selected
session's current-user pipe. `--wait` checks the owner, child and backend
process identities and waits for the loopback listener to disappear. The
default deadline is 10 seconds, adjustable with `--timeout-ms`. Repeating
the command is safe. If a launcher crashes during startup, use the same
`disconnect --session <id> --wait` command to remove leftover generated
configuration from its private directory.

If the interrupted launcher never printed an ID, run `rovia sessions --cleanup --json`.
This explicit sweep removes recognized stale markers and their temporary
backend configs. It skips live processes, linked paths and unknown records.
A nonzero `failed` count means cleanup should be retried after closing any
open files. Ordinary `sessions` remains read-only.

On Windows each foreground launcher enters a separate job before starting
the backend or client. Job creation failure prevents launch. Killing a
synthetic launcher in the Windows fixture closed its child listener while
the control session remained active. Other operating systems do not have
this crash containment guarantee.

## Coverage observed

The controlled Windows test uses two simultaneous curl.exe 8.23.0 children,
two synthetic HTTP proxy fixtures and a fixed IPv4 loopback destination.
The fixtures forward only to that destination with distinct route markers.

| Workload | Observation |
| --- | --- |
| Windows curl.exe 8.23.0 launched with inherited `NO_PROXY=*` | The launcher cleared the override. Each child received its own route marker. |
| Independent control process | The destination observed the direct request. |
| Routed curl.exe with an explicit proxy opt-out | The request went direct. |
| Windows cmd.exe exiting with 37 | The runner returned 37. |
| Synthetic egress rejection | The runner rejected the route before launching the child. |
| Backend reported stopped after launch | The runner terminated its sleeping child and did not try the second route. |

The fixture demonstrates environment handling. It does not validate a real
relay, TLS tunneling, client DNS, IPv6, UDP, QUIC or arbitrary applications.
A client can ignore environment variables or make separate direct connections.
`--strict` fails before launch because environment variables cannot enforce a
kill switch. A successful generic HTTP probe does not prove service availability.
