# Windows field validation

## What the numbers cover

One Windows x64 workstation, one existing Xray upstream and one short
sample window. The isolated path used Rovia's sing-box client, a disposable
loopback Shadowsocks relay and the existing Xray HTTP proxy. The relay kept
the upstream credentials in the existing client. The `--system` path used
that client's Windows loopback listener directly. No subscriptions or
production configuration files were imported. The results do not compare
providers or predict long-lived sessions.

## Codex workflow

Each job required a model turn, a change to a small Python module, a
successful test command executed by Codex, unchanged test bytes and a
second independent test run. Each used a fresh directory. The harness
sampled established TCP sockets by client PID roughly every 160 ms.
Socket sampling can miss short connections, other processes and UDP.

| Job | Intended path | Client socket observed | Local checks | Elapsed |
| --- | --- | --- | --- | ---: |
| Count even integers | Rovia shared proxy, before override detection | Existing Xray proxy | Pass | 32.09 s |
| Sort unique values | Explicit existing proxy | Selected listener | Pass | 31.58 s |
| Sum positive integers | Explicit existing proxy | Selected listener | Pass | 34.39 s |

Three jobs passed their functional checks. Two matched the intended
listener. No non-loopback TCP connection owned by those Codex processes
was seen in the samples. A one-off external address comparison through
the relay and the existing proxy returned the same address. That cannot
distinguish which listener a client used.

The first job exposed a proxy assignment in the Codex home `.env`.
The launcher now reports that conflict before opening an isolated route
and rechecks at child creation. An explicit `--system` run can match the
existing proxy without changing either configuration. The Windows proxy
snapshot was restored after the shared test. Both external runs left it
unchanged. Neither external run establishes that Codex used a Rovia-owned
transport.

In the initial control, three model turns returned exit code zero and
none completed the required file change and test. The later harness also
selected the Windows sandbox explicitly and provided a local test
interpreter. The launcher removed stale Desktop package identity hints
for the standalone executable. These changes prevent a causal comparison
of model success rates. A task receipt records the process outcome. The
caller still needs to verify the work.

Public health endpoints on the chat, source hosting and package services
returned their first bytes in 973, 1011 and 1032 ms on the existing proxy
during one preflight. These are unauthenticated HTTP samples.

## Timing and resource use

| Measurement | Result |
| --- | --- |
| Three alternating isolated startup pairs, baseline `33b601a` | 3.69 / 3.98 / 3.73 s |
| Same lightweight child, after parallel egress validation | 2.17 / 2.06 / 2.03 s |
| Median startup improvement | 3.73 to 2.06 s, about 45% |
| Median of peak launcher and backend working sets | 84.1 to 84.4 MiB |
| Fresh HTTPS requests through the isolated proxy | 30/30 expected HTTP 204 responses in 70.53 s |
| HTTP request duration | Median 1.006 s, nearest-rank p95 1.078 s |
| Isolated probe run | 86.5 MiB peak, 0.781 CPU seconds for launcher and backend combined |
| Two existing-proxy jobs | Launcher peaks 52.4 and 54.4 MiB, 0.672 CPU seconds each |
| Codex peaks measured separately | 353.9 / 323.3 / 361.2 MiB |

Working sets are sampled RSS and can include shared pages. The isolated
totals exclude the loopback relay, existing Xray process and test client.
The shared test peaked at 158.4 MiB across launcher, host and backend.
Different process counts make these scenarios unsuitable for a direct
memory comparison. The samples do not establish idle power use or day-long
stability.

## Disconnection, TUN and leak checks

- Terminating the isolated test backend interrupted the child with a
  nonzero status in about 0.38 s. No test child, listener or session file
  remained. A process monitor has a detection window.
- The elevated test restricted the Windows TUN to one reserved IPv4 and
  one reserved IPv6 destination, with local responders. Global strict
  routing and system DNS takeover were disabled for this fixture.
  TCP over IPv6, UDP over both families, a port 53 canary and a QUIC
  handshake succeeded. The first IPv4 TCP request failed and a later one
  succeeded. The revised startup path requires consecutive samples of
  preferred addresses and route ownership for both families.
- Real Windows Firewall rules applied only to a disposable test executable.
  Direct IPv4 and IPv6 attempts were blocked during protection, loopback
  proxy use succeeded and a missing proxy failed. Both direct paths
  recovered after rule removal. Guard status returned to disabled.
  The .NET 8 fixture and Windows network adapter list no longer showed
  the adapter. A later PowerShell (.NET 10) enumeration still reported
  a down interface with the test name. It had no unicast addresses, DNS
  servers, gateways or active test routes. These observations do not
  establish complete removal of all Windows interface metadata.
- The second elevation request was cancelled before the fixture started.
  The cold-start fix and live proxy-drop fallback remain unverified on
  the real adapter. The updated ordered DNS rules passed the sing-box
  1.14.10 configuration check. Runtime tests cover readiness transitions.
- The five-path privacy command reported unconfigured observers. No public
  DNS resolver, native IPv6, UDP or QUIC leak verdict is available.
  [Configure dedicated observers](PRIVACY-CHECKS.md) before drawing those
  conclusions. Full default-route capture, machine-wide DNS behavior,
  sleep/resume and repeated physical network changes remain unmeasured.

## Repeating the checks

Use [the launch preview](AI-CLI.md#codex-on-windows) with an isolated data
directory. Compare the listener that the client actually connects to with
the selected endpoint. Keep separate counts for process exit, successful
tests and route agreement. Use a disposable client and controlled addresses
for privileged tests. Record baseline settings before the test, then
verify that protection rules, adapters, listeners and session files return
to their original state. Keep credentials, host identifiers, addresses,
raw prompts and subprocess logs out of published results.
