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

Each task starts a separate sing-box mixed or Xray HTTP inbound bound to
127.0.0.1. The child receives HTTP proxy variables and a cleared NO_PROXY.
The launcher leaves the system proxy, PAC, TUN, routes and parent environment
alone. No administrative permissions are required. Other local processes that
know the port can use the loopback proxy. This is not an access-control
boundary.

The default startup budget is 120 seconds. Pass `--timeout-ms 30000` before
`--` to change it. The budget does not limit the duration of a running child.
After launch the route stays pinned. Backend failure interrupts the task and
Rovia never retries the command. Ctrl+C requests cancellation.

## Coverage observed

The controlled Windows test uses two simultaneous curl.exe 8.23.0 children,
two synthetic HTTP proxy fixtures and a fixed IPv4 loopback destination.
The fixtures forward only to that destination with distinct route markers.

| Workload | Observation |
| --- | --- |
| Windows curl.exe 8.23.0 with the task environment | Each child received its own route marker. |
| Independent control process | The destination observed the direct request. |
| Routed curl.exe with an explicit proxy opt-out | The request went direct. |
| Windows cmd.exe exiting with 37 | The runner returned 37. |

The fixture demonstrates environment handling. It does not validate a real
relay, TLS tunneling, client DNS, IPv6, UDP, QUIC or arbitrary applications.
A client can ignore environment variables or make separate direct connections.
`--strict` fails before launch because environment variables cannot enforce a
kill switch. A successful generic HTTP probe does not prove service availability.
