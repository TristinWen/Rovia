# Windows field validation

See [R15.3 primary handoff](PRIMARY-R15.3.md) for the Windows 10808 migration, CLI and rollback checks.

See [R15.2 standby recovery results](FAILOVER-R15.2.md) for the real Codex workflow with isolated primary packet loss.

See [R15.1 stability results](STABILITY-R15.1.md) for the 30-minute Windows run, paired route memory trials, isolated outage tests and their limits.

## R15 Windows x64 validation

The earlier measurements below describe earlier builds. R15 used an isolated data directory, a real HY2 route and a real VLESS route. The launcher selected the user's test endpoints for ChatGPT, GitHub and PyPI. Public HTTPS checks alone cannot verify a signed-in model request. The Codex CLI used the existing account through an authorized temporary home. The test removed its temporary login link and kept the existing Windows proxy and user .env in place.

### Codex

Each trial requested a change to a small Python module, required the client to run the local test, compared test bytes, parsed the completed model turn and independently reran the assertions. No production repository or credentials were passed into the task prompts.

| Rovia build stage | Route and workload | Result | Elapsed seconds | Launcher + proxy peak MiB |
| --- | --- | --- | ---: | ---: |
| R5 control | HY2, wrapper, count even integers | Pass | 51.48 | 110.2 |
| Task observation | HY2, global rules with direct matches blocked, count even integers | Pass | 42.23 | 117.5 |
| Task observation | HY2, same policy, unique sort | Pass | 38.50 | 106.8 |
| Task observation | HY2, same policy, sum positives | Pass | 45.16 | 107.2 |
| Project and JSONL | VLESS, count even integers | Pass | 55.39 | 99.9 |
| Project and JSONL | HY2 + VLESS standby, count even integers | Pass | 57.42 | 155.5 |
| Guarded standby retest | HY2 + VLESS standby, count even integers | Pass | 49.39 | 163.9 |
| R15 publish | HY2 + VLESS standby, count even integers | Pass | 48.61 | 154.2 |
| R15 fixture retest | HY2 + VLESS standby, count even integers | Pass | 70.27 | 153.0 |
| R15 with project-local interpreter | HY2 + VLESS standby, count even integers | Pass | 85.92 | 159.1 |

The first three single-route trials recorded 64/66, 61/62 and 60/61 expected-listener samples. Memory associated all three trials with a single route. All had zero process exit and a separate passing test. The first standby run matched the assigned relay in Rovia's observations (74/75). An external sampler originally looked only for a backend listener, so it could not recognize the foreground relay. After including the launcher listener it independently observed the expected destination too. No off-loopback Codex TCP peer appeared in the samples. This is partial evidence, not verification of every packet or of public egress identity.

The timeline caught failed commands inside successful model turns. Several attempts reported an unrecognized command involving a Python path in the Windows sandbox. Codex recovered within the turn. The final fixture explicitly supplies the interpreter in the task directory. It completed eight commands with no failed tool event. The assigned listener was observed in 101 of 102 internal samples and by the external sampler. Stderr still contained 'not supported' text, with no failed turn attributed to it. The sample is small and workloads repeat. There is no reliability percentage for arbitrary tasks or evidence of a sustained performance improvement. Peak working sets exclude Codex itself, other proxies and the sampler.

### Recovery and enrollment

- During a separate test with a single child, the harness terminated only the disposable primary sing-box process after a successful HTTPS request. Two runs observed promotion after about 1.91 and 1.92 seconds, including status-query delay. The latter used the Windows upstream socket guard. A new HTTPS request from the same client succeeded on the VLESS backup. The timeline recorded primary failure and standby promotion. The process was not replayed. This was not a live migration of an existing stream.
- Two simultaneous isolated tasks ran on distinct real routes. Stopping the first left one live session. Stopping the other left none. The release build repeated the check.
- Temporary local self-signed HY2 and TUIC v5 servers used an existing external proxy for internet access. The published CLI received HTTP 204 with the correct certificate fingerprints and rejected both mismatches. No public TUIC node was tested.
- A native test on the interactive Windows desktop confirmed shell registration, hidden status updates, restoration using a synthetic window message, repeated minimization, settings preservation and disposal. The test did not move or click the user's mouse.
- A local sampler comparison with three TCP children measured 1281/1469 ms of CPU over 50 samples before and 391/375 ms after. All 50 samples in each run saw the expected listener. The microbenchmark does not include the proxy or a model workflow.
- A clean solution build reported zero warnings and errors. All 506 tests passed. There were seven additional native tray checks. No seven-day soak, physical network handoff, system-wide leak audit, new elevated TUN test or Authenticode signing was performed for R15.

## Earlier tests · what the numbers cover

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
