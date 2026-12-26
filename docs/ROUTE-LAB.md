# Route lab

Open **Network tools → Routing rules → Route lab** after adding or updating
the rows in the editor. Supply known connection fields and compare the
saved policy with the draft. Rows are one-based and include disabled rows
in the numbering. Application rules follow profile rows. A saved profile
can differ from the currently running proxy until the next connection.

The lab runs offline. It does not fetch rule sets, run regular expressions
from untrusted profiles or resolve domains. First match wins. An earlier
unresolved condition reports **Unknown** even if a later row would match.
Supply both a domain and an IP to model a known resolution. TUN DNS
handling, external sets and missing process metadata may require live
validation. A result describes a hypothetical connection at the backend.
It cannot prove that an application uses that backend.

## CLI

~~~powershell
rovia rules explain --domain github.com --ip 192.0.2.1 --port 443 --network tcp --protocol tls --process git.exe --inbound mixed-in --json
rovia rules lint --profile Work --json
rovia rules diff --profile Work --json
Get-Content -Raw -Encoding UTF8 .\tests.json | rovia rules diff --profile Work --stdin --json
Get-Content -Raw -Encoding UTF8 .\tests.json | rovia rules test --profile Work --stdin --json
~~~

Omit `--profile Work` from explain, lint or test to use the saved active
policy. Lint checks exact repeated conditions, conflicting identical
conditions and shadowing by a catch-all port range. Warnings also cover
broad direct access and workload compatibility. Absence of a warning
does not prove that all dynamic predicates are reachable.

Paste JSON using **Test clipboard JSON** or supply the same file on stdin.
Use up to 64 cases and lowercase `proxy`, `direct` or `block` expectations.
Diff permits cases without an expectation. Test returns exit code 2 for
any failed or unknown decision. Results reference the original case number.

~~~json
{
  "tests": [
    { "name": "UDP 443", "port": 443, "network": "udp", "expect": "block" },
    { "name": "LAN", "ip": "192.168.1.5", "port": 443, "network": "tcp", "expect": "direct" }
  ]
}
~~~

## Undo

Use `rovia rules snapshot --json` before applying changes. List up to
twelve local snapshots with `rovia rules snapshots --json`. To restore
the saved routing and DNS file, use `rovia rules restore <snapshotId> --json`
and reconnect. A snapshot taken without an active file restores that
absence. Snapshots include user-defined domains and resolver information.
They exclude separate application rules, named profiles and node credentials.

## Task-only restriction

~~~powershell
rovia preflight --profile auto --workload coding --deny-direct --dry-run --json
rovia run --profile auto --workload coding --deny-direct --dry-run --json -- client.exe
~~~

The optional `--deny-direct` turns every direct rule into a block inside
the isolated proxy for this workload. This includes LAN exceptions.
Existing blocks and match order remain intact. DNS settings are unchanged.
The preview reports `directRulesBlocked`. Remove `--dry-run` to actually
test, and remove `--json` when launching the client for real.

Use only with a private workload. Shared sessions and process-dependent
policies cannot use this mode. Clients can still bypass the proxy by
ignoring environment variables. This option does not enforce a firewall.
