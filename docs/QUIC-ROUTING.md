# QUIC routes and ordered profiles

## Import

Paste a `hy2://`, `hysteria2://` or TUIC v5 `tuic://uuid:password@host:port`
link in Desktop, or pipe a single line into `rovia import --stdin --json`.
Add `--dry-run` to preview the protocol and TLS verification mode. Keep
share links out of command arguments. Plain and base64 subscriptions
use the same parsers. Percent-encode reserved characters in credentials.

- HY2 supports `sni`, `alpn`, `obfs=salamander`, `obfs-password`,
  `mport=443,5000-5100`, `hopInterval=30`, `upmbps` and `downmbps`.
  Port ranges can also appear in the authority. Leave Desktop override
  fields blank to keep link values. The server must listen on those ports.
- TUIC v5 supports `sni`, `alpn`, `congestion_control` (cubic, bbr,
  new_reno) and `udp_relay_mode` (native or quic).
- TLS uses system trust by default. A link explicitly requesting
  `insecure=1` or `allowInsecure=true` without a pin disables server
  certificate verification. Avoid this option on public networks.
  A 64-hex-digit `pinSHA256` takes precedence. Rovia checks the leaf
  certificate on a QUIC connection before handing its verified public
  key to sing-box. Pinned `check-config` also requires a live handshake.
  Pin verification requires platform QUIC support and a reachable first port.
  A certificate change between the two connections using the same public
  key is indistinguishable to the second check.
- If Windows closes a pinned TUIC or HY2 handshake before the certificate callback, Rovia can
  retry certificate retrieval using OpenSSL with `s_client -quic`.
  Install Git for Windows with a compatible OpenSSL build or set
  `ROVIA_OPENSSL` to the absolute path of a trusted openssl.exe.
  The configured fingerprint must still match.
- A QUIC probe measures a handshake. It does not authenticate a user.
  An inconclusive probe stays eligible for an actual proxy egress check.
  Use `rovia run --profile auto -- <program>` for an isolated task or
  connect a shared profile before `rovia speed-test --json`.

## Desktop

On Windows, enable Minimize to tray and minimize the window to hide it.
Click the notification icon to restore it. The icon and tooltip show
connection changes while hidden. Exit UI keeps a detached connection
running. Disconnect first if you want to stop it.

Open **Network tools → Routing rules**. Start with Global or Bypass CN,
or load a saved profile. Edit a row, press **Update row** or **Add rule**,
and order it with the arrows. Save a preset to keep a draft. Save and
apply writes the active configuration. Reconnect for changes to take effect.

Enter one match per line, such as `domain:example.org`, `full:api.example.org`,
`ip:192.0.2.0/24`, `process:app.exe`, `geoip:private`, `geoip:cn`
or `geosite:google`. Local sets use sing-box binary .srs or source .json
files selected on this device. The file, clipboard and HTTPS import
buttons load Rovia profile JSON for review. They reject local file references.
A URL import is a one-time fetch. Preview v2rayN JSON from a file, clipboard or URL before applying it.
Import accepts a single rule, a list, a rules or routing.rules wrapper,
or a stored RuleSet containing a list or its serialized JSON.
Review the rule order, final action and direct exceptions before saving.
Custom outbound tags and unsupported conditions can prevent conversion.
Reconnect after applying changes. Some service IP and GFW sets use
MetaCubeX instead of SagerNet.

To preview without saving, use PowerShell 7 with UTF-8 input.
The converted native profile is in the result field.

```powershell
Get-Content -Encoding utf8 -Raw .\v2rayN.json | .\rovia.exe rules convert --stdin --json
```

## Agent workflow

```powershell
.\rovia.exe rules list --json
.\rovia.exe rules show --json
.\rovia.exe rules preset bypass-cn --json
Get-Content -Raw .\profile.json | .\rovia.exe rules check --stdin --json
Get-Content -Raw .\profile.json | .\rovia.exe rules save --stdin --json
.\rovia.exe rules use Work --json
```

Example profile.json

```json
{
  "Name": "Work",
  "Order": 1,
  "DomainStrategy": "as_is",
  "Rules": [
    { "Name": "Block UDP 443", "Networks": ["udp"], "Ports": ["443"], "Action": "Block" },
    { "Name": "Example", "DomainSuffixes": ["example.org"], "Action": "Proxy" },
    { "Name": "LAN", "PrivateIp": true, "Action": "Direct" }
  ]
}
```

The response envelope contains the profile in `result`. Send only that
object on stdin. For a single-step save and activation use `rules apply
--stdin --json`. The check command validates structure without fetching
remote sets or verifying local files. Use `rules show Work --json` to
read a saved profile. Treat these outputs as private because they include
user-selected paths and domains. `rules delete Work --json` removes the
saved copy. `rules reset --json` deletes the active routing.json including
its DNS policy, leaving named profiles and separate app rules intact.
Back up pre-existing settings before replacing them.

Rules accept Enabled, Name, Action, Domains, DomainSuffixes, IpCidrs,
PrivateIp, ProcessNames, Networks, Ports, Protocols, Inbounds and RuleSets.
List fields use string arrays. Actions are Proxy, Direct and Block.
Ports accept individual numbers and inclusive ranges. Inbounds are
mixed-in and tun-in. Protocols enable sniffing. DomainStrategy accepts
as_is, prefer_ipv4, prefer_ipv6, ipv4_only and ipv6_only. Resolving first
may send DNS queries for domains later blocked. Keep as_is to avoid that.

The first enabled match wins. Separate application rules follow the
profile, then unmatched traffic uses the proxy. The presets block client
UDP port 443 and allow private IP and local domain traffic to go directly.
Bypass CN additionally uses SagerNet geographic sets downloaded over
the proxy. Availability and classification depend on those remote files.
Only use trusted sources. Profile rules apply to Rovia's sing-box
backend. XHTTP rejects custom rules. An external proxy selected with
`--system` owns its own routing policy. A workload with direct or
process-specific rules cannot certify one common route for the sampler
and the application.
