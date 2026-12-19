# Rovia for developer tools and AI clients

This is a design proposal. The first release should let a developer run one
supported CLI through a chosen route while other applications keep their
existing network settings. A successful launch alone cannot prove traffic
coverage or anonymity.

## What works today

- The [CLI](../src/Rovia.Cli/Program.cs) starts a detached host with a per-user
  mutex and control pipe. On Windows it defaults to the system proxy. TUN is
  optional. Neither mode scopes a connection to one child process.
- `runtime-info` returns JSON for Desktop compatibility. Status, ranking and
  history use text. A speed test can return success with unavailable metrics.
- Node credentials and subscription URLs use Windows DPAPI in local storage.
  Import commands still take secrets as arguments. `check-config` prints
  backend configuration and `xhttp-profiles` prints full share links.
- Startup checks general HTTP egress. Automatic monitoring ranks TCP probes,
  and switching stops the previous backend before starting the next.
  The sing-box adapter applies routing and DNS rules from `routing.json`.
  The Xray adapter does not apply those rules.

## Priorities and limits

**P0** covers protected inputs and output, session-scoped permissions,
structured commands and verifiable task isolation. Support a dry run that
lists affected applications, DNS policy, required permissions and how to undo
the change. Status and diagnosis should work without reading raw secrets.

**P1** adds streaming diagnostics, task-aware route switching and recovery.
A strict mode should block unapproved direct traffic through crashes and
reconnection. Provide a clearly labeled local recovery action. Keep this
opt-in until failure tests pass. Windows [VPN routing](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/vpn/vpn-routing)
and [LockDown behavior](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/vpn/vpn-security-features)
are useful references. Rovia does not currently implement a kill switch.

**P2** can expose the same constrained operations through an optional local
agent adapter. Reuse CLI permission checks and validation. The adapter
should have neither unrestricted shell access nor automatic elevation.

Network observers can still see connections to a relay. Its operator can
observe traffic metadata, and accounts or cookies can identify a user.
The [EFF privacy guide](https://ssd.eff.org/module/choosing-vpn-thats-right-you)
explains these limits. Report measured coverage and unknowns explicitly.

## Proposed commands

These examples describe future syntax. The profile name refers to a local
configuration. The child keeps its own standard input, output and error streams.

```text
rovia capabilities --json
rovia import --stdin
rovia run --profile work --dry-run --json -- ai-client chat
rovia run --profile work -- ai-client chat
rovia status --session <id> --json
rovia diagnose --profile work --target api --json
rovia disconnect --session <id> --wait --json
```

## First release criteria

### Isolate each task

1. Bind a loopback listener for each session. Set proxy variables only in the
   child environment. Test two simultaneous sessions with different routes and
   an unrelated control process. Verify each destination sees the expected
   route. The parent environment, Windows proxy, PAC and routes must stay intact.
2. Publish a tested client and version matrix. Check inherited `NO_PROXY`,
   clients that ignore proxy variables and child processes that open their own
   sockets. Report unsupported coverage explicitly. Reject strict profiles when
   the requested traffic policy cannot be enforced by the client and backend.
3. Give each launch an operation ID and a deadline. Cancel timed-out startup
   before returning. Repeating a stop request must be safe. `--wait` succeeds
   only after owned listeners and processes have exited. Verify the child's
   exit code is preserved and cancellation never stops another session.

### Provide a versioned machine interface

- Emit one JSON object on stdout for each control command. Include
  `schemaVersion`, `operationId`, `sessionId`, `state`, `result` and `error`.
  Keep this schema independent of the Desktop runtime protocol. Preserve the
  current text output for callers that omit `--json`.
- Include effective mode, backend, DNS policy, route health, measurement age
  and declared coverage. Use numeric milliseconds and UTC timestamps.
  Test schema fixtures under multiple locales. A busy, timed-out or failed
  measurement must return a distinct error code, retry guidance and nonzero
  exit status. Mark partial measurements explicitly.

### Keep credentials and task content private

- Read secrets from stdin or a protected local reference. Return validation
  results without rendering raw configurations. Restrict secret exports to an
  explicit local action outside the agent interface.
- Allowlist diagnostic fields. Test synthetic tokens in URLs, passwords,
  node labels, service errors and request bodies. Scan process arguments,
  Rovia output, logs, history and unpacked diagnostic archives for those values.
  Never capture prompts, model responses or authorization headers.

## Reliability and traffic coverage tests

Use controlled endpoints and synthetic traffic. Record the backend, mode,
client version and observed path for every run. Publish untested combinations
as unverified. Passing one mode gives no evidence about another.

| Test | Acceptance criterion |
| --- | --- |
| DNS, IPv4 and IPv6 | Compare resolver logs and destination observations with the declared policy. Test dual-stack and IPv6-only destinations. Separate local bootstrap lookups from application DNS. |
| UDP and QUIC | Exercise both protocols independently of HTTP. Record direct, proxied or blocked traffic. Reject strict coverage claims when any required flow can leave directly. |
| Mode coverage | Repeat tests for the proposed task mode, Windows system proxy and elevated sing-box TUN. Reject unsupported Xray TUN and any required routing rule the selected backend cannot apply. |
| Crashes and resume | Terminate the launcher, host and backend separately. Repeat after sleep, resume and network changes. Check for late activation, stale routes, dead listeners and orphan processes. Restore only settings Rovia owns. |
| Long streams | Hold a test SSE or WebSocket stream for 30 minutes. Defer score-only switches during a task. On actual failure, report interruption, verify replacement egress and never replay a request automatically. |
| Service diagnostics | Probe an explicitly configured target without credentials. Distinguish DNS, TLS, time to first byte, stream stalls and HTTP 401, 403, 429 and 5xx responses. A generic egress check cannot establish service availability. |
