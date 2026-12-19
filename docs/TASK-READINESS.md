# Task readiness for AI workflows

A coding assistant might stream model output, read a repository and consult
a package registry during one job. A route can be fast for one service and
unusable for another. Rovia tests a set of public health endpoints together
and starts a proxy-aware child only if one candidate meets the whole plan.

## Configure once

In Desktop choose **Task readiness → Service targets**. Add HTTPS aliases
for endpoints you control or trust. Choose **New workload**, select up to
six aliases and set a first-body-byte limit for each. Set the optional
gap limit only on a synthetic stream that emits multiple chunks.
**Test auto routes** starts a temporary proxy and tests the plan without
starting any application. You can cancel this operation.

To test an existing proxy, choose the connected Rovia proxy or a trusted
local Windows proxy. The equivalent CLI options are `--active` and
`--system`. These tests use one endpoint and leave it running. For Codex
launches, copy the command and use a [launch preview](AI-CLI.md#codex-on-windows)
to check client overrides. A successful HTTP probe cannot prove which
proxy the client will actually use.

For file-based setup, use the Rovia data directory (or `ROVIA_DATA_DIR`).
The following addresses are reserved examples. Replace them with
unauthenticated endpoints before any live test. Keep API keys, prompt data,
account identifiers and signed URLs out of these files.

`service-targets.json`

```json
{
  "targets": {
    "model": "https://model.example.org/sample-stream",
    "repo": "https://git.example.org/health",
    "packages": "https://packages.example.org/status"
  }
}
```

`workloads/coding.json`

```json
{
  "version": 1,
  "needs": [
    { "target": "model", "firstByteMs": 1200, "maxGapMs": 300 },
    { "target": "repo", "firstByteMs": 650 },
    { "target": "packages", "firstByteMs": 500 }
  ]
}
```

A name contains 1–40 ASCII letters, digits, hyphens or underscores.
The CLI reserves the `--` prefix for options. Choose a
non-sensitive name and public aliases. Use distinct case-sensitive target
aliases. First byte accepts 1–30000 ms, and the optional maximum gap
accepts 1–5000 ms. Both are inclusive. The example limits illustrate the
format. Tune them for your endpoints.

## Automate a task

The following commands work offline with local configuration. The preview
requires at least one compatible saved route. It never connects or starts
the application. The first three discovery commands do not need a route.

```text
rovia capabilities --json
rovia workloads --json
rovia workloads show coding --json
rovia preflight --profile auto --workload coding --dry-run --json
rovia run --profile auto --workload coding --dry-run --json -- ai-client chat
```

For a live test without a child, use the following command. Exit 0 with
`state=passed` means a candidate met every requirement during that check.
Inspect `result.trials[].checks[]` on rejection. Map each zero-based
`sample.slot` to the ordered dependencies from `workloads show`.
When no proxy verified egress there can be no service samples.

```text
rovia preflight --profile auto --workload coding --json
```

To actually start a program, replace `ai-client chat` with a trusted local
command. A live run always probes afresh, even after a successful preflight.
The child's input, output and exit status belong to the child. Rovia reports
a session ID and receipt status separately on stderr. Do not automatically
retry on a nonzero status. The program may already have executed.

```text
rovia run --profile auto --workload coding -- ai-client chat
```

- Auto mode ranks compatible saved nodes using TCP probes, then tries up
  to three ranked candidates before launch. Use one explicit route ID to
  restrict the choice. Backend provisioning, TCP ranking and generic egress
  checks can contact services outside your plan. The candidate cap applies
  to trial routes, not to the number of TCP probes.
- A verified candidate gets one isolated loopback proxy. All dependencies
  are sampled concurrently on that endpoint, using a bounded public GET for
  each service. Rovia rechecks backend identity before accepting results.
  Only one complete trial can pass. A child receives that proxy, stays
  pinned and is never automatically relaunched.
- The default startup budget is 120 seconds. Use `--timeout-ms` before
  the separator to change it. Each service has its own sampling deadline.
  Direct and process-specific routing rules prevent a reliable comparison
  and produce `unsupported_policy`. Review them before using a workload.
- `first-byte` and `stream-gap` identify missed limits. `insufficient`
  includes absent data or a stream observed in one read. `service-error`
  includes HTTP failures and timeouts. Any of these rejects the candidate.
  Only the configured health response is observed. Model tokens, account
  access and the application's subsequent network path remain unverified.

## Replay and local privacy

Use **Task readiness** to select a receipt, edit the limits, then select
the original receipt and recheck offline. For example, an observed 463 ms
pause fails a 300 ms limit. With a 500 ms limit the same sample could pass,
provided all other requirements also pass. This is a simulation. The old
receipt stays intact and never authorizes a launch.

```text
rovia receipts --json
rovia receipts --replay <receipt-id> --workload coding --json
rovia receipts --clear --confirm --json
```

Replays require identical ordered aliases and endpoint URLs. Adding a gap
budget to a previous single-byte sample leaves insufficient evidence.
Clearing affects all workloads. To skip storage, uncheck **Save this test**
or add `--no-receipt` to a workload command before any `--` separator.

The newest 32 receipts share a local `workload-history.json` file. It
stores timestamps, random IDs, outcomes, timing limits, measurements and a
deterministic fingerprint of ordered aliases and URLs. Someone with local
access could correlate the fingerprint with known endpoints. The receipts
omit raw URLs, route names, arguments, response content and prompts. These
are editable local records, unsuitable as tamper-proof audit evidence.

See [service diagnostics](SERVICE-DIAGNOSTICS.md) for timing details and
[task sessions](TASK-SESSIONS.md) for proxy coverage. This preflight cannot
enforce how a client handles direct sockets, DNS, UDP or QUIC. Use a
controlled test environment to establish coverage.
