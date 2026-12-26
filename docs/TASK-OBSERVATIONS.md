# Task observations on Windows

A running proxy or successful preflight cannot establish where a client actually connected.
Start a foreground session with `rovia run` and inspect it from a second terminal using the same data directory.

```text
rovia paths --json
rovia paths --session <id> --json
rovia status --session <id> --json
rovia disconnect --session <id> --wait --json
```

## Reading the evidence

The session host samples established IPv4 and IPv6 TCP peers for the launched process and
up to 127 living descendants. It checks process creation times to reduce PID reuse errors.
The initial sampling interval is 250 ms for roughly 10 seconds, then one second.
The on-disk session view refreshes every five seconds or sooner on a new path classification.

Each `result.sessions[].path` has counts of **snapshots**, not requests, bytes or distinct sockets.
A snapshot can contribute to more than one counter.

| Status | Observations since startup |
| --- | --- |
| `partial` | At least one peer matched the assigned local proxy port. No non-loopback peer was sampled. |
| `mixed` | Both the assigned endpoint and non-loopback peers were sampled. |
| `mismatch` | A non-loopback peer was sampled and the assigned endpoint has not been seen. |
| `unknown` | No matching or remote TCP connection has been observed, or sampling was unavailable. |

`expected` counts matches, `offLoopback` counts samples with a non-local peer and `otherLoopback`
includes unrelated local traffic such as IPC. The latter cannot identify another proxy on its own.
Other sockets may be inbound or intercepted by TUN. Short connections, exited descendants,
inaccessible processes and detached services may be missed. No verdict is available for client DNS,
UDP, QUIC, the external proxy's upstream or the public IP. Sampling never enforces a policy.

`workingSetBytes`, `cpuMs` and `descendants` describe the latest sampled tree.
CPU time sums the current processes' lifetimes and can decrease as children exit.
`peakWorkingSetBytes` is the largest sampled sum, including potentially shared pages.

## Timeline and retention

```text
rovia incident last --json
rovia incident list --json
rovia incident show <id> --json
rovia incident clear --json
```

The local `task-incidents.json` archive stores at most 32 finished sessions and 48 events per session.
It records timestamps, session IDs, mode, bounded event codes, aggregate samples and process outcome.
It excludes command arguments, executable names, destinations, ports, payloads and application output.
A network change or gap in sampling is a timestamped observation, not a root-cause diagnosis.
`exit-zero` describes a process exit. Verify the actual work separately.
Do not retry a command solely because the network changed.

To avoid writing a timeline, supply `--no-receipt` before the `--` separator or set
`ROVIA_NO_RECORD=1` in the launching environment. Live session markers remain necessary for
local control and are normally removed on exit. Clearing the archive leaves active sessions
and independent workload receipts intact. Active tasks may still publish a report when they finish.
Preflight and dry runs produce no incidents. Crash termination and disk errors may leave no report.

## Standby limits

A protected foreground task can retain one loopback listener while changing which backend
receives future TCP streams. Existing connections stay with their original backend.
A dead backend cannot transfer in-flight requests or their application state to another route.
After a successful one-way switch, a later failure ends protection. No command is replayed.
Monitoring validates the selected leg and checks for two consecutive failed health probes
before switching due to egress degradation. A lost backend identity triggers immediate
revalidation of the standby. Authentication, server availability and end-to-end work completion
remain separate from sampled TCP evidence.
