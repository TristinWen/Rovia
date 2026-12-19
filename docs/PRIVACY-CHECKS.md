# Checking diagnostic traffic paths

`rovia privacy --json` inspects local configuration and active runtime status. It sends no probes. A disconnected session or missing configuration produces an explicit report with no measurements.

`rovia privacy --test --json` runs only configured checks for the active session, in parallel, with six seconds per path. It never obtains an automatic direct baseline. There are no bundled external test servers or periodic privacy checks.

**System tests can reveal the current public address or DNS resolver to the servers you configure.** Keep `allowSystemTests` empty unless you authorize this. A system-proxy setting alone does not redirect ordinary UDP sockets. A TUN, operating-system rule or another network application can also affect the observed path. Start with the dry run and inspect `via` and `reason`.

## Configuration

Create `privacy-checks.json` under `ROVIA_DATA_DIR` or the usual local Rovia data directory. This is readable local JSON. Use only dedicated servers and a DNS zone you operate or are authorized to test. Do not add secrets. All domains and addresses in this example are reserved placeholders. Replace them with your own endpoints and independently known reference addresses before testing.

```json
{
  "ipv4": "https://v4.example.org/egress",
  "ipv6": "https://v6.example.org/egress",
  "dns": "https://reports.example.org/resolver",
  "dnsZone": "query.example.org",
  "udp": "udp://192.0.2.12:4433",
  "quic": "https://192.0.2.13/egress",
  "allowSystemTests": [],
  "proxyEgress": ["192.0.2.1", "2001:db8::1"],
  "directEgress": ["192.0.2.2", "2001:db8::2"],
  "proxyResolvers": ["192.0.2.3"],
  "directResolvers": ["192.0.2.4"]
}
```

- The default IPv4 and IPv6 probes use distinct HTTPS hosts through Rovia's loopback proxy. Configure an A-only host for IPv4 and an AAAA-only host for IPv6. Each observation must have the expected address family. These probes describe the proxy path only.
- To specifically test OS-level IPv4 or IPv6 routing, add `ipv4` or `ipv6` to `allowSystemTests` and replace its endpoint with an HTTPS URL using a matching IP literal, for example `https://[2001:db8::40]/egress`. This replaces that family's proxied check. A hostname is rejected for direct IP tests.
- Add individual names such as `dns`, `udp` or `quic` to `allowSystemTests` only if intentional. DNS uses a fresh query through the OS resolver and retrieves the associated observation via the local proxy. UDP sends one datagram to an IP literal on an operator-selected port from 1024 through 65535. QUIC uses HTTPS over HTTP/3 with exact version negotiation and an IP literal. It never falls back to TCP.
- HTTPS endpoints use port 443, normal certificate validation and no redirects, cookies, user info, query strings or fragments. IP endpoints must present a valid certificate for that IP address.

## Controlled responder contract

Each test generates a fresh 32-character hexadecimal nonce. A valid response is a short ASCII line of the form `ROVIA1 <nonce> <observed-IP>`, at most 128 bytes. Return a numeric address with no port. Rovia checks the nonce, compares the observation to the corresponding reference sets in memory, and omits raw addresses, URLs, queries and server responses from the report.

| Path | Controlled server behavior |
| --- | --- |
| IPv4, IPv6 and QUIC | Handle `GET <configured-path>/<nonce>`. Return HTTP 200 with the source address seen for that connection. |
| DNS | Record the recursive source address at the authoritative DNS server for `<nonce>.<dnsZone>.`. The HTTPS report endpoint receives `GET <configured-path>/<nonce>` and returns that resolver address, never the address of the HTTP request. Return an error if no observation exists or multiple resolvers make it ambiguous. |
| UDP | Accept `ROVIA1 <nonce>` over UDP. Reply once to the sender from the receiving endpoint with the observed source address. Restrict access and rate-limit the responder. |

Do not trust forwarded address headers from the caller. Expire observations immediately after use and avoid request logging. A UDP nonce correlates replies but does not authenticate the server. DNS results describe the last recursive hop visible to the authoritative zone, which can be shared across paths.

## Interpreting a report

`tested` means at least one probe was attempted. Each check names the path and method. `verified` means that this particular observation matched one unambiguous configured reference. A `proxy` or `direct` label depends on the accuracy of those references. An unexpected direct match warrants reviewing the route and testing again.

`unknown` includes missing consent, missing or overlapping references, unexpected addresses, a wrong IP family, missing data, network failure or timeout. `unsupported` indicates an unavailable transport, including failed HTTP/3 negotiation. Never infer protection from an unavailable protocol or one successful request. These tests do not certify traffic from other applications, other domains, browser-specific DNS or future network conditions.
