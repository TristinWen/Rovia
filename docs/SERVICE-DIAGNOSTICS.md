# Service response diagnostics

Create `service-targets.json` in the Rovia data directory only when you want to run these tests. Replace the reserved example names with public, unauthenticated health endpoints you own or trust. Use a dedicated GET endpoint for a synthetic stream. Never put keys, tokens, signed paths, account identifiers or prompts in this file. The configuration file is readable local JSON.

```json
{
  "targets": {
    "ai": "https://health.example.org/ready",
    "ai-stream": "https://health.example.org/sample-stream"
  }
}
```

With Rovia connected, run one of these commands.

```text
rovia diagnose --target ai --json
rovia diagnose --target ai-stream --profile auto --stream --json
```

An alias has 1–48 ASCII letters, digits, underscores or hyphens. Aliases are case sensitive. Targets must be DNS names using HTTPS on port 443, without user information, query strings or fragments. The optional profile must match the active node's display name or ID, including its opaque CLI ID. `auto` accepts the current route. These commands never switch routes. An unavailable session, mismatched profile or route change invalidates the measurement.

The probe uses the active numeric loopback HTTP or SOCKS5 proxy, checks TLS normally, disables redirects and cookies, and never tries a direct connection. The server receives a GET from the selected egress. Use endpoints where this is safe. No account credentials, prompts or request bodies are sent. Rovia's diagnostic report keeps measurements and the configured alias only. No HTTP headers or response contents are copied into the report or written to a file.

## Reading the result

- `connectMs` measures the local TCP connection to the proxy. `headersMs` measures elapsed time through proxy negotiation, upstream TLS and response headers.
- `firstByteMs` measures elapsed time to the first body byte. A heartbeat, compressed chunk or whitespace can arrive before a generated token. This cannot establish model generation latency or authenticated account availability.
- The normal mode stops after one body byte. Streaming mode records bytes, read count and the largest interval between reads. Reads count client buffer deliveries, which may combine multiple server events. `single-read` and `no-content` provide insufficient evidence for stability.
- `sampleComplete` means the requested sample completed. The stream sample ends at EOF or 64 KiB (`sample-limit`). A capped result says nothing about the rest of the stream.
- Limits are 5 seconds for local connect, 12 seconds for response headers, 5 seconds per body read and 30 seconds overall. `first-byte-timeout` and `stream-stalled` distinguish a silent response from a pause after data started. A stalled read contributes to `largestGapMs`.
- Inspect `result.status` and `result.httpStatus` even on a completed command. Authentication errors, rate limits, access denial, redirects, HTTP failures, TLS errors and interruptions are classified separately. A response from a health endpoint does not certify an entire provider or model.
